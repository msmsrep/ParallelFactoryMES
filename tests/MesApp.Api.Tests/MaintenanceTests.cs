using System.Net;
using System.Net.Http.Json;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Maintenance;
using MesApp.Core.Contracts.Common;
using MesApp.Core.Contracts.Execution;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Contracts.Inventory;
using MesApp.Core.Contracts.Masters;
using MesApp.Core.Contracts.Production;
using MesApp.Core.Contracts.Quality;
using MesApp.Core.Contracts.Users;
using MesApp.Core.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace MesApp.Api.Tests;

public class MaintenanceTests
{
    private static async Task<EquipmentResponse> CreateEquipmentAsync(HttpClient admin)
    {
        var response = await admin.PostAsJsonAsync("/api/equipments",
            new EquipmentRequest("EQ-01", "プレス機", "第1工場", EquipmentStatus.Available,
                MaintenanceType.Calendar, 90m, "金型・ベルト"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<EquipmentResponse>())!;
    }

    private static async Task<ToolResponse> CreateToolAsync(
        HttpClient admin, int? lifeCount = 1000, decimal? lifeHours = null)
    {
        var response = await admin.PostAsJsonAsync("/api/tools",
            new ToolRequest("T-01", "金型A", "型", lifeCount, lifeHours, ToolStatus.Available));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ToolResponse>())!;
    }

    [Fact]
    public async Task 治工具の利用実績と引当をCSVで取り込める()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var tool = await CreateToolAsync(admin, lifeCount: 1000);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var orderNo = order.Order.OrderNo;

        // 1行でも誤り（回数も時間も無い）があれば、正しい行も登録しない
        var invalid = await Phase3TestData.ImportActualCsvAsync(admin, "tool-usages", $$"""
            ToolCode,OrderNo,Sequence,UsageCount,UsageHours,RecordedAt
            T-01,{{orderNo}},1,850,,2026-09-01 10:00
            T-01,,,0,,
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("使用回数"));

        // 作業指示に紐づけた利用実績が寿命の累計に入り、閾値の80%で警告になる
        var usages = await Phase3TestData.ImportActualCsvAsync(admin, "tool-usages", $$"""
            ToolCode,OrderNo,Sequence,UsageCount,UsageHours,RecordedAt
            T-01,{{orderNo}},1,850,,2026-09-01 10:00
            """);
        Assert.True(usages.Succeeded, string.Join(" / ", usages.Errors.Select(e => e.Message)));
        var saved = Assert.Single((await admin.GetFromJsonAsync<PagedResult<ToolUsageResponse>>("/api/tool-usages"))!.Items);
        Assert.Equal(order.WorkOrders[0].Id, saved.WorkOrderId);
        // オフセットの無い日時は工場（サーバー）の時刻として読む。CI は UTC で動くので +09:00 を決め打ちしない
        var recordedAt = new DateTime(2026, 9, 1, 10, 0, 0);
        Assert.Equal(new DateTimeOffset(recordedAt, TimeZoneInfo.Local.GetUtcOffset(recordedAt)), saved.RecordedAt);
        var life = (await admin.GetFromJsonAsync<List<ToolLifeStatusRow>>("/api/tool-usages/life-status"))!;
        Assert.True(Assert.Single(life).IsWarning);

        // 引当→払出まで1行で進める。使用中の治工具を別の作業指示へ引き当てる行は単票と同じく拒否する
        var issues = await Phase3TestData.ImportActualCsvAsync(admin, "tool-issues", $$"""
            ToolCode,OrderNo,Sequence,Issue,Return,Note
            T-01,{{orderNo}},1,true,false,前段取りで使用
            """);
        Assert.True(issues.Succeeded, string.Join(" / ", issues.Errors.Select(e => e.Message)));
        var issued = Assert.Single((await admin.GetFromJsonAsync<List<ToolIssueResponse>>("/api/tool-issues"))!);
        Assert.Equal(ToolIssueStatus.Issued, issued.Status);
        Assert.NotNull(issued.IssuedToName);

        var inUse = await Phase3TestData.ImportActualCsvAsync(admin, "tool-issues", $$"""
            ToolCode,OrderNo,Sequence,Issue,Return
            T-01,{{orderNo}},2,true,true
            """);
        Assert.False(inUse.Succeeded);
        Assert.Equal(2, Assert.Single(inUse.Errors).Line);
        Assert.Single((await admin.GetFromJsonAsync<List<ToolIssueResponse>>("/api/tool-issues"))!);

        // 引当は生産管理の権限（作業者は取り込めない）
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await Phase3TestData.PostActualCsvAsync(operator_, "tool-issues",
            "ToolCode,OrderNo,Sequence\nT-01,X,1\n")).StatusCode);
    }

    [Fact]
    public async Task 治工具を作業指示へ引き当てて払出し返却できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var tool = await CreateToolAsync(admin, lifeCount: 100);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var first = order.WorkOrders[0];
        var second = order.WorkOrders[1];

        var allocated = await admin.PostAsJsonAsync("/api/tool-issues",
            new ToolAllocateRequest(tool.Id, first.Id, "前段取りで使用"));
        Assert.Equal(HttpStatusCode.Created, allocated.StatusCode);
        var issue = (await allocated.Content.ReadFromJsonAsync<ToolIssueResponse>())!;
        Assert.Equal(ToolIssueStatus.Allocated, issue.Status);

        // 現物は1つしかないので、他の作業指示へは引き当てられない
        var conflict = await admin.PostAsJsonAsync("/api/tool-issues",
            new ToolAllocateRequest(tool.Id, second.Id, null));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // 払出（受領確認）→ 返却で、治工具は再び引当可能になる
        var issued = await admin.PostAsJsonAsync($"/api/tool-issues/{issue.Id}/issue",
            new ToolIssueReceiveRequest(null));
        issued.EnsureSuccessStatusCode();
        var issuedBody = (await issued.Content.ReadFromJsonAsync<ToolIssueResponse>())!;
        Assert.Equal(ToolIssueStatus.Issued, issuedBody.Status);
        Assert.NotNull(issuedBody.IssuedAt);
        Assert.NotNull(issuedBody.IssuedToName);

        // 払出済みは取り消せない（返却で戻す）
        var cancelAfterIssue = await admin.PostAsJsonAsync($"/api/tool-issues/{issue.Id}/cancel",
            new ToolIssueCloseRequest(null));
        Assert.Equal(HttpStatusCode.Conflict, cancelAfterIssue.StatusCode);

        var returned = await admin.PostAsJsonAsync($"/api/tool-issues/{issue.Id}/return",
            new ToolIssueCloseRequest("摩耗なし"));
        returned.EnsureSuccessStatusCode();
        Assert.Equal(ToolIssueStatus.Returned,
            (await returned.Content.ReadFromJsonAsync<ToolIssueResponse>())!.Status);

        var afterReturn = await admin.GetFromJsonAsync<ToolResponse>($"/api/tools/{tool.Id}");
        Assert.Equal(ToolStatus.Available, afterReturn!.Status);

        var reallocated = await admin.PostAsJsonAsync("/api/tool-issues",
            new ToolAllocateRequest(tool.Id, second.Id, null));
        Assert.Equal(HttpStatusCode.Created, reallocated.StatusCode);
    }

    [Fact]
    public async Task 寿命に達した治工具は引き当てられない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var tool = await CreateToolAsync(admin, lifeCount: 100);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);

        // 閾値まで使い切る（E-60-20-02 の寿命到達と同じ条件で引当を止める）
        (await admin.PostAsJsonAsync("/api/tool-usages",
                new ToolUsageRequest(tool.Id, order.WorkOrders[0].Id, 100, null)))
            .EnsureSuccessStatusCode();

        var rejected = await admin.PostAsJsonAsync("/api/tool-issues",
            new ToolAllocateRequest(tool.Id, order.WorkOrders[0].Id, null));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

        // メンテナンス中も引き当てられない（治工具コードは一意なので別コードで登録する）
        var created = await admin.PostAsJsonAsync("/api/tools",
            new ToolRequest("T-02", "金型B", "型", null, null, ToolStatus.UnderMaintenance));
        created.EnsureSuccessStatusCode();
        var maintained = (await created.Content.ReadFromJsonAsync<ToolResponse>())!;
        var underMaintenance = await admin.PostAsJsonAsync("/api/tool-issues",
            new ToolAllocateRequest(maintained.Id, order.WorkOrders[0].Id, null));
        Assert.Equal(HttpStatusCode.Conflict, underMaintenance.StatusCode);
    }

    [Fact]
    public async Task 寿命分析で使用ペースから寿命到達の見込みを出せる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var tool = await CreateToolAsync(admin, lifeCount: 100);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);

        // 1日で20回使用 → 残り80回、1日平均20回なので4日後に到達する見込み
        (await admin.PostAsJsonAsync("/api/tool-usages",
                new ToolUsageRequest(tool.Id, order.WorkOrders[0].Id, 20, null)))
            .EnsureSuccessStatusCode();

        var rows = await admin.GetFromJsonAsync<List<ToolLifeAnalysisRow>>("/api/tool-usages/life-analysis");
        var row = Assert.Single(rows!, r => r.ToolCode == tool.Code);
        Assert.Equal(20, row.CumulativeCount);
        Assert.Equal(80, row.RemainingCount);
        Assert.Equal(20, row.PeriodUsageCount);
        Assert.Equal(1, row.UsageDays);
        Assert.Equal(20m, row.AveragePerDay);
        Assert.Equal(1, row.WorkOrderCount);
        Assert.Equal(20m, row.AveragePerWorkOrder);
        Assert.NotNull(row.EstimatedLifeReachedOn);

        // 期間外だけを指定すると使用実績が無いので見込みは出さない（0ではなくnull）
        var empty = await admin.GetFromJsonAsync<List<ToolLifeAnalysisRow>>(
            "/api/tool-usages/life-analysis?from=2020-01-01&to=2020-01-31");
        var emptyRow = Assert.Single(empty!, r => r.ToolCode == tool.Code);
        Assert.Equal(0, emptyRow.PeriodUsageCount);
        Assert.Null(emptyRow.AveragePerDay);
        Assert.Null(emptyRow.EstimatedLifeReachedOn);
        // 累計（寿命の消化）は期間に関係なく通算で見る
        Assert.Equal(20, emptyRow.CumulativeCount);
    }

    [Fact]
    public async Task 保全手順書のCRUDと版数管理ができる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        var created = await admin.PostAsJsonAsync("/api/maintenance-procedures",
            new MaintenanceProcedureRequest("PROC-01", "プレス機月次点検", equipment.Id, null,
                "1. 電源遮断\n2. ベルト張力確認\n3. 給油"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var procedure = await created.Content.ReadFromJsonAsync<MaintenanceProcedureResponse>();
        Assert.Equal(1, procedure!.Version);
        Assert.Equal(equipment.Name, procedure.TargetEquipmentName);

        // 見直し（E-20-30-06）で版数が上がる
        var updated = await admin.PutAsJsonAsync($"/api/maintenance-procedures/{procedure.Id}",
            new MaintenanceProcedureRequest("PROC-01", "プレス機月次点検", equipment.Id, null,
                "1. 電源遮断\n2. ベルト張力確認\n3. 給油\n4. 安全カバー確認"));
        var updatedBody = await updated.Content.ReadFromJsonAsync<MaintenanceProcedureResponse>();
        Assert.Equal(2, updatedBody!.Version);
    }

    [Fact]
    public async Task 手順書の必要スキルを持たない者は保全実績を登録できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        var skillCreated = await admin.PostAsJsonAsync("/api/skills",
            new SkillRequest("SK-EL", "電気工事士", SkillType.Certification, true));
        var skill = (await skillCreated.Content.ReadFromJsonAsync<SkillResponse>())!;

        var created = await admin.PostAsJsonAsync("/api/maintenance-procedures",
            new MaintenanceProcedureRequest("PROC-EL", "制御盤点検", equipment.Id, null, "1. 遮断\n2. 端子増し締め", skill.Id));
        var procedure = (await created.Content.ReadFromJsonAsync<MaintenanceProcedureResponse>())!;
        Assert.Equal("電気工事士", procedure.RequiredSkillName);

        var orderCreated = await admin.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(equipment.Id, null, null, procedure.Id, null,
                MaintenanceRequestType.Spot, "制御盤の異音"));
        var order = (await orderCreated.Content.ReadFromJsonAsync<MaintenanceOrderResponse>())!;
        var record = new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now, null, "点検完了", null);

        // 資格なし → 400、指示は完了しない
        var rejected = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record", record);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        // 資格を付与すると登録できる
        var users = await admin.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users");
        var me = users!.Single(u => u.UserName == TestAuth.AdminUser);
        (await admin.PutAsJsonAsync($"/api/users/{me.Id}/skills",
            new List<UserSkillRequest> { new(skill.Id, null, DateOnly.FromDateTime(DateTime.Today).AddYears(1)) }))
            .EnsureSuccessStatusCode();
        var recorded = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record", record);
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
    }

    /// <summary>消耗品を1品目登録した設備と、その在庫ロットを用意する</summary>
    private static async Task<(EquipmentResponse Equipment, ProductResponse Part, LotResponse Lot, int LocationId)>
        SetupConsumablePartAsync(HttpClient admin, decimal stockQuantity)
    {
        var equipment = await CreateEquipmentAsync(admin);
        var part = await MasterTests.CreateProductAsync(admin, "PT-02", "Oリング", ProductType.Material);
        var location = await admin.PostAsJsonAsync("/api/locations",
            new LocationRequest("LOC-M", LocationAreaType.MaterialWarehouse, null));
        location.EnsureSuccessStatusCode();
        var locationId = (await location.Content.ReadFromJsonAsync<LocationResponse>())!.Id;

        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts",
            new List<EquipmentPartRequest> { new(part.Id, MaintenancePartCategory.Consumable, 2m, null) }))
            .EnsureSuccessStatusCode();

        var lot = await Phase3TestData.ReceiveAsync(admin, part.Id, stockQuantity, locationId);
        return (equipment, part, lot, locationId);
    }

    private static async Task<MaintenanceOrderResponse> CreateSpotOrderAsync(HttpClient admin, int equipmentId)
    {
        var response = await admin.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(equipmentId, null, null, null, null,
                MaintenanceRequestType.Spot, "Oリング交換"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<MaintenanceOrderResponse>())!;
    }

    [Fact]
    public async Task 保全指示の手入力番号は自動採番の形式と既存の番号を拒否する()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        using var scope = factory.Services.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<MesApp.Api.Services.MaintenanceOrderService>();
        await InventoryTests.AssertManualNumberAsync(
            no => orders.CreateAsync(new MaintenanceOrderCreateRequest(equipment.Id, null, null, null, null,
                MaintenanceRequestType.Spot, null), no, null, default),
            "mt-1", "PM-001", o => o.OrderNo, "MT");
    }

    [Fact]
    public async Task 保全計画をCSVで取り込み設備と予定日で指して指示を発行できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        // 1行でも誤り（未登録の設備）があれば全件取り消す
        var invalid = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-plans", """
            EquipmentAssetNo,Category,PlanYear,ScheduledDate,CycleDays,Note
            EQ-01,Periodic,,2026-09-30,30,
            EQ-99,Periodic,2026,,,
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("EQ-99"));
        Assert.Empty((await admin.GetFromJsonAsync<List<MaintenancePlanResponse>>("/api/maintenance-plans"))!);

        // 常に新規登録。計画年度を省略すると予定日の年
        var plans = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-plans", """
            EquipmentAssetNo,Category,PlanYear,ScheduledDate,CycleDays,Note
            EQ-01,定期,,2026-09-30,30,月次点検
            EQ-01,Periodic,2026,2026-10-30,30,
            EQ-01,Unplanned,2026,2026-10-30,,
            """);
        Assert.True(plans.Succeeded, string.Join(" / ", plans.Errors.Select(e => e.Message)));
        var saved = (await admin.GetFromJsonAsync<List<MaintenancePlanResponse>>("/api/maintenance-plans"))!;
        Assert.Equal(3, saved.Count);
        Assert.Equal(2026, saved.Single(p => p.Note == "月次点検").PlanYear);

        // 設備と予定日が一致する未指示の計画が1件なら、その計画から指示を作り、計画は指示済みになる。
        // 2件あればどれか決まらないので行エラー（全件取り消し）
        var ambiguous = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-orders", """
            MaintenanceNo,EquipmentAssetNo,ScheduledDate,FromPlan
            PM-1,EQ-01,2026-09-30,true
            PM-2,EQ-01,2026-10-30,true
            """);
        Assert.False(ambiguous.Succeeded);
        Assert.Contains(ambiguous.Errors, e => e.Line == 3 && e.Message.Contains("2 件"));

        var ordered = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-orders", """
            MaintenanceNo,EquipmentAssetNo,ScheduledDate,FromPlan
            PM-1,EQ-01,2026-09-30,true
            """);
        Assert.True(ordered.Succeeded, string.Join(" / ", ordered.Errors.Select(e => e.Message)));
        var planId = saved.Single(p => p.ScheduledDate == new DateOnly(2026, 9, 30)).Id;
        var order = (await admin.GetFromJsonAsync<PagedResult<MaintenanceOrderResponse>>("/api/maintenance-orders"))!.Items.Single();
        Assert.Equal(planId, order.MaintenancePlanId);
        Assert.Equal(MaintenanceRequestType.Planned, order.RequestType);
        Assert.Equal(MaintenancePlanStatus.Ordered,
            (await admin.GetFromJsonAsync<MaintenancePlanResponse>($"/api/maintenance-plans/{planId}"))!.Status);

        // 指示済みになった計画はもう指せない
        var again = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-orders", """
            MaintenanceNo,EquipmentAssetNo,ScheduledDate,FromPlan
            PM-3,EQ-01,2026-09-30,true
            """);
        Assert.False(again.Succeeded);

        // 計画の登録は単票と同じく保全の権限（作業者は取り込めない）
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await Phase3TestData.PostActualCsvAsync(operator_, "maintenance-plans",
            "EquipmentAssetNo,PlanYear\nEQ-01,2026\n")).StatusCode);
    }

    [Fact]
    public async Task 保全指示と保全実績をCSVで取り込み消費部材を引き落とせる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, consumable, lot, locationId) = await SetupConsumablePartAsync(admin, 10m);
        // 資産管理部品（在庫引落しの対象外）も同じ設備に持たせる
        var belt = await MasterTests.CreateProductAsync(admin, "PT-01", "主軸ベルト", ProductType.Material);
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts", new List<EquipmentPartRequest>
        {
            new(consumable.Id, MaintenancePartCategory.Consumable, 2m, null),
            new(belt.Id, MaintenancePartCategory.Asset, 1m, null),
        })).EnsureSuccessStatusCode();
        var beltLot = await Phase3TestData.ReceiveAsync(admin, belt.Id, 2m, locationId);
        // 必要スキルつきの手順書（取り込む管理者はこのスキルを持たない）
        Assert.True((await Phase3TestData.ImportCsvAsync(admin, "masters/csv/skills",
            "Code,Name,Type\nSK-EL,電気工事,Certification\n")).Succeeded);
        Assert.True((await Phase3TestData.ImportCsvAsync(admin, "masters/csv/maintenance-procedures",
            "ProcedureNo,Title,TargetEquipmentAssetNo,RequiredSkillCode,Steps\nMP-EL,配線点検,EQ-01,SK-EL,1. 絶縁を測る\n")).Succeeded);

        var orders = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-orders", """
            MaintenanceNo,EquipmentAssetNo,RequestType,ProcedureNo,ScheduledDate,Note
            CSV-MT-1,EQ-01,突発,,2026-09-02,Oリング交換
            CSV-MT-2,EQ-01,Planned,,2026-09-30,
            CSV-MT-3,EQ-01,Spot,MP-EL,,
            """);
        Assert.True(orders.Succeeded, string.Join(" / ", orders.Errors.Select(e => e.Message)));
        Assert.Equal(3, orders.Created);

        // 単票と同じ判定：計画保全は保全担当者だけ、自動採番の形式（MT〜）の番号は使えない。1行でも誤りがあれば全件取消
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        var denied = await Phase3TestData.ImportActualCsvAsync(operator_, "maintenance-orders", """
            MaintenanceNo,EquipmentAssetNo,RequestType
            OP-MT-1,EQ-01,Spot
            OP-MT-2,EQ-01,Planned
            MT-1,EQ-01,Spot
            """);
        Assert.False(denied.Succeeded);
        Assert.Contains(denied.Errors, e => e.Line == 3 && e.Message.Contains("保全担当者"));
        Assert.Contains(denied.Errors, e => e.Line == 4 && e.Message.Contains("自動採番"));
        Assert.Equal(3, (await admin.GetFromJsonAsync<PagedResult<MaintenanceOrderResponse>>(
            "/api/maintenance-orders?pageSize=100"))!.Total);

        // 資産管理部品を書いた行があると、正しい実績の行も含めて全件取り消す（在庫も戻る）
        var withAsset = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-records", $"""
            MaintenanceNo,StartedAt,EndedAt,Result,PartLotNumber,PartLocationCode,PartQuantity
            CSV-MT-1,2026-09-02 08:30,2026-09-02 09:00,交換完了,{lot.LotNumber},LOC-M,3
            CSV-MT-2,2026-09-02 10:00,,点検完了,{beltLot.LotNumber},LOC-M,1
            """);
        Assert.False(withAsset.Succeeded);
        Assert.Contains(withAsset.Errors, e => e.Line == 3 && e.Message.Contains("資産管理部品"));
        Assert.Equal(10m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));

        // 同じ番号の行は1件の実績にまとまり、行ごとの消費部材を引き落とす。部材の無い実績も書ける
        var records = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-records", $"""
            MaintenanceNo,StartedAt,EndedAt,Result,PartLotNumber,PartLocationCode,PartQuantity,PartNote
            CSV-MT-1,2026-09-02 08:30,2026-09-02 09:00,交換完了,{lot.LotNumber},LOC-M,3,
            CSV-MT-1,,,,{lot.LotNumber},LOC-M,2,予備も交換
            CSV-MT-2,2026-09-02 10:00,,点検完了,,,,
            """);
        Assert.True(records.Succeeded, string.Join(" / ", records.Errors.Select(e => e.Message)));
        Assert.Equal(2, records.Created);
        Assert.Equal(5m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));
        var saved = (await admin.GetFromJsonAsync<PagedResult<MaintenanceOrderResponse>>(
            "/api/maintenance-orders?pageSize=100"))!.Items;
        var first = saved.Single(o => o.OrderNo == "CSV-MT-1");
        Assert.Equal(MaintenanceOrderStatus.Completed, first.Status);
        Assert.Equal(2, Assert.Single(first.Records).Parts.Count);

        // 手順書の必要スキルは取り込んだユーザーと照合する。完了した指示に2件目の実績は入らない
        var rejected = await Phase3TestData.ImportActualCsvAsync(admin, "maintenance-records", """
            MaintenanceNo,StartedAt
            CSV-MT-3,2026-09-02 11:00
            CSV-MT-2,2026-09-02 12:00
            """);
        Assert.False(rejected.Succeeded);
        Assert.Contains(rejected.Errors, e => e.Line == 2 && e.Message.Contains("電気工事"));
        Assert.Contains(rejected.Errors, e => e.Line == 3);
    }

    [Fact]
    public async Task 保全実績の消費部材で在庫が引き落とされ消耗材モニタリングに集計される()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, part, lot, locationId) = await SetupConsumablePartAsync(admin, 10m);
        var order = await CreateSpotOrderAsync(admin, equipment.Id);

        var recorded = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow,
                "目視で劣化を確認", "交換完了", null, false,
                [new MaintenanceRecordPartRequest(lot.Id, locationId, 3m, "2本のうち3本使用")]));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);

        var saved = (await recorded.Content.ReadFromJsonAsync<MaintenanceOrderResponse>())!;
        var line = Assert.Single(Assert.Single(saved.Records).Parts);
        Assert.Equal("PT-02", line.ProductCode);
        Assert.Equal(lot.LotNumber, line.LotNumber);
        Assert.Equal(3m, line.Quantity);

        // 引落しは InventoryService 経由なので、在庫と在庫履歴の両方に出る
        Assert.Equal(7m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));
        var transactions = await admin.GetFromJsonAsync<PagedResult<TransactionResponse>>(
            $"/api/inventory/transactions?productId={part.Id}");
        Assert.Contains(transactions!.Items,
            x => x.Type == InventoryTransactionType.MaintenanceIssue && x.Quantity == 3m);

        // 消耗材モニタリング（E-20-10-04）：消費数量と現在庫が並ぶ
        var consumption = await admin.GetFromJsonAsync<List<MaintenancePartConsumptionRow>>(
            "/api/maintenance-orders/parts-consumption");
        var row = Assert.Single(consumption!);
        Assert.Equal("PT-02", row.ProductCode);
        Assert.Equal(3m, row.Quantity);
        Assert.Equal(1, row.RecordCount);
        Assert.Equal(7m, row.StockOnHand);

        // 期間で絞れる（SQLiteはDateTimeOffsetの比較をSQLへ翻訳できないため、取り出してから絞る経路を通す）
        // 期間はAPIが製造日で切るので、今日も製造日で取る（UTCの暦日だと日本の7〜9時に1日ずれて外れる）
        var today = (await admin.GetFromJsonAsync<BusinessDateResponse>("/api/business-date"))!.Today;
        var inRange = await admin.GetFromJsonAsync<List<MaintenancePartConsumptionRow>>(
            $"/api/maintenance-orders/parts-consumption?from={today.AddDays(-1):yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Single(inRange!);
        var outOfRange = await admin.GetFromJsonAsync<List<MaintenancePartConsumptionRow>>(
            $"/api/maintenance-orders/parts-consumption?from={today.AddDays(1):yyyy-MM-dd}");
        Assert.Empty(outOfRange!);
    }

    [Fact]
    public async Task 消耗材モニタリングの期間は製造日の境界で切られる()
    {
        // 暦日のUTC 0時で切っていると、JSTの 05:59 と 06:01 はどちらも同じ「UTC前日」に入り
        // 振り分けられない。製造日境界（6時・Asia/Tokyo）で切れていれば前日と当日に分かれる
        using var factory = new ApiFactory(new Dictionary<string, string>
        {
            ["BusinessDay:BoundaryHour"] = "6",
            ["BusinessDay:TimeZone"] = "Asia/Tokyo",
        });
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, _, lot, locationId) = await SetupConsumablePartAsync(admin, 10m);

        var jst = TimeSpan.FromHours(9);
        var targetDate = new DateOnly(2026, 9, 3);
        // 境界の直前＝前日（9/2）の製造日、直後＝当日（9/3）の製造日
        await RecordConsumptionAsync(admin, equipment.Id, lot.Id, locationId, 1m,
            new DateTimeOffset(2026, 9, 3, 5, 59, 0, jst));
        await RecordConsumptionAsync(admin, equipment.Id, lot.Id, locationId, 2m,
            new DateTimeOffset(2026, 9, 3, 6, 1, 0, jst));

        var onTarget = await admin.GetFromJsonAsync<List<MaintenancePartConsumptionRow>>(
            $"/api/maintenance-orders/parts-consumption?from={targetDate:yyyy-MM-dd}&to={targetDate:yyyy-MM-dd}");
        Assert.Equal(2m, Assert.Single(onTarget!).Quantity);

        var onPrevious = await admin.GetFromJsonAsync<List<MaintenancePartConsumptionRow>>(
            $"/api/maintenance-orders/parts-consumption?from={targetDate.AddDays(-1):yyyy-MM-dd}" +
            $"&to={targetDate.AddDays(-1):yyyy-MM-dd}");
        Assert.Equal(1m, Assert.Single(onPrevious!).Quantity);

        // 2日をまとめて指定すれば両方入る（終端は翌製造日の開始時刻＝半開区間）
        var both = await admin.GetFromJsonAsync<List<MaintenancePartConsumptionRow>>(
            $"/api/maintenance-orders/parts-consumption?from={targetDate.AddDays(-1):yyyy-MM-dd}" +
            $"&to={targetDate:yyyy-MM-dd}");
        Assert.Equal(3m, Assert.Single(both!).Quantity);
    }

    /// <summary>指定時刻に始まった保全実績を1件記録する（部材を1行消費する）</summary>
    private static async Task RecordConsumptionAsync(
        HttpClient admin, int equipmentId, int lotId, int locationId,
        decimal quantity, DateTimeOffset startedAt)
    {
        var order = await CreateSpotOrderAsync(admin, equipmentId);
        var recorded = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record",
            new MaintenanceRecordRequest(startedAt, startedAt.AddMinutes(30), null, "交換完了", null, false,
                [new MaintenanceRecordPartRequest(lotId, locationId, quantity, null)]));
        recorded.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task 資産管理部品と在庫不足は保全実績の消費部材にできない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, _, lot, locationId) = await SetupConsumablePartAsync(admin, 5m);

        // 在庫不足は400。実績ごと弾くので指示は未完了のまま
        var order = await CreateSpotOrderAsync(admin, equipment.Id);
        var shortage = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.UtcNow, null, null, null, null, false,
                [new MaintenanceRecordPartRequest(lot.Id, locationId, 99m, null)]));
        Assert.Equal(HttpStatusCode.BadRequest, shortage.StatusCode);
        var stillOpen = await admin.GetFromJsonAsync<MaintenanceOrderResponse>(
            $"/api/maintenance-orders/{order.Id}");
        Assert.Equal(MaintenanceOrderStatus.Instructed, stillOpen!.Status);
        Assert.Equal(5m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));

        // 資産管理部品（金型）は数量在庫の引落し対象外
        var mold = await MasterTests.CreateProductAsync(admin, "PT-01", "金型A", ProductType.Material);
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts",
            new List<EquipmentPartRequest> { new(mold.Id, MaintenancePartCategory.Asset, 1m, null) }))
            .EnsureSuccessStatusCode();
        var moldLot = await Phase3TestData.ReceiveAsync(admin, mold.Id, 2m, locationId, lotNumber: "MOLD-1");
        var asset = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.UtcNow, null, null, null, null, false,
                [new MaintenanceRecordPartRequest(moldLot.Id, locationId, 1m, null)]));
        Assert.Equal(HttpStatusCode.BadRequest, asset.StatusCode);
        Assert.Equal(2m, await Phase3TestData.GetStockQuantityAsync(admin, moldLot.Id));
    }

    [Fact]
    public async Task 設備の保全部品を品目参照で管理でき資産管理部品と消耗品を区別できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        var mold = await MasterTests.CreateProductAsync(admin, "PT-01", "金型A", ProductType.Material);
        var oring = await MasterTests.CreateProductAsync(admin, "PT-02", "Oリング", ProductType.Material);

        var saved = await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts",
            new List<EquipmentPartRequest>
            {
                new(mold.Id, MaintenancePartCategory.Asset, 1m, "資産番号で個体管理"),
                new(oring.Id, MaintenancePartCategory.Consumable, 2m, null),
            });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var parts = await saved.Content.ReadFromJsonAsync<List<EquipmentPartResponse>>();
        Assert.Equal(["PT-01", "PT-02"], parts!.Select(p => p.ProductCode));
        Assert.Equal(MaintenancePartCategory.Asset, parts![0].Category);
        Assert.Equal(2m, parts[1].QuantityPer);

        // 同じ品目を2行は400
        var duplicated = await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts",
            new List<EquipmentPartRequest>
            {
                new(oring.Id, MaintenancePartCategory.Consumable, 1m, null),
                new(oring.Id, MaintenancePartCategory.Consumable, 2m, null),
            });
        Assert.Equal(HttpStatusCode.BadRequest, duplicated.StatusCode);

        // 存在しない品目は400
        var missing = await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts",
            new List<EquipmentPartRequest> { new(9999, MaintenancePartCategory.Consumable, 1m, null) });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // 一括置換（工順と同じ方式）：残した行だけになる
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}/parts",
            new List<EquipmentPartRequest> { new(oring.Id, MaintenancePartCategory.Consumable, 3m, null) }))
            .EnsureSuccessStatusCode();
        var after = await admin.GetFromJsonAsync<List<EquipmentPartResponse>>(
            $"/api/equipments/{equipment.Id}/parts");
        Assert.Equal("PT-02", Assert.Single(after!).ProductCode);
        Assert.Equal(3m, after![0].QuantityPer);
    }

    [Fact]
    public async Task 設備稼働ログを作業指示に紐付けるとロットの履歴から辿れる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        // 指図を展開して作業指示と産出ロットを作る
        var product = await MasterTests.CreateProductAsync(admin, "FG-01", "完成品", ProductType.Product);
        var process = await MasterTests.CreateProcessAsync(admin, "PR-01", "組立");
        (await admin.PutAsJsonAsync($"/api/products/{product.Id}/routing",
            new List<RoutingStepRequest> { new(1, process.Id, 30m, 10m, null, null, null, null, null) }))
            .EnsureSuccessStatusCode();
        var order = await admin.PostAsJsonAsync("/api/manufacturing-orders",
            new CreateManufacturingOrderRequest(product.Id, 10m, null,
                ManufacturingOrderType.Normal, null, null));
        var orderBody = await order.Content.ReadFromJsonAsync<ManufacturingOrderResponse>();
        await admin.PostAsync($"/api/manufacturing-orders/{orderBody!.Id}/approve", null);
        var expanded = await admin.PostAsJsonAsync(
            $"/api/manufacturing-orders/{orderBody.Id}/expand", new ExpandRequest(null));
        var detail = await expanded.Content.ReadFromJsonAsync<ManufacturingOrderDetailResponse>();
        var workOrder = detail!.WorkOrders.First();

        var start = DateTimeOffset.Now.AddHours(-4);

        // 存在しない作業指示は400
        var missing = await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running,
                start, start.AddHours(1), null, null, 9999));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // 作業指示に紐付けた稼働（PQC×EQCの交差点）と、紐付かないアイドル
        var linked = await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running,
                start, start.AddHours(3), null, null, workOrder.Id));
        linked.EnsureSuccessStatusCode();
        var linkedBody = await linked.Content.ReadFromJsonAsync<EquipmentLogResponse>();
        Assert.Equal(workOrder.WorkOrderNo, linkedBody!.WorkOrderNo);

        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Idle,
                start.AddHours(3), start.AddHours(4), null, null)))
            .EnsureSuccessStatusCode();

        // 作業指示で絞り込める
        var filtered = await admin.GetFromJsonAsync<PagedResult<EquipmentLogResponse>>(
            $"/api/equipment-logs?workOrderId={workOrder.Id}");
        Assert.Equal(1, filtered!.Total);

        // アイドルはサマリの時間区分に出て、稼働率の分母にも入る（3/4=75%）
        var summary = await admin.GetFromJsonAsync<List<EquipmentUtilizationRow>>("/api/equipment-logs/summary");
        var row = Assert.Single(summary!);
        Assert.Equal(1m, row.IdleHours);
        Assert.Equal(75m, row.UtilizationRate);

        // 産出ロットの履歴から設備稼働履歴を辿れる（H-30-10-04）
        var location = await admin.PostAsJsonAsync("/api/locations",
            new LocationRequest("LOC-01", LocationAreaType.ProductWarehouse, "A-1"));
        location.EnsureSuccessStatusCode();
        var locationBody = await location.Content.ReadFromJsonAsync<LocationResponse>();
        var record = await admin.PostAsJsonAsync($"/api/work-orders/{workOrder.Id}/production-records",
            new ProductionRecordRequest(10m, 0m, start, start.AddHours(3), locationBody!.Id, false));
        record.EnsureSuccessStatusCode();
        var recordBody = await record.Content.ReadFromJsonAsync<ProductionRecordResponse>();
        var lotId = recordBody!.OutputLotId;
        Assert.NotNull(lotId);
        var history = await admin.GetFromJsonAsync<LotHistoryResponse>($"/api/traceability/{lotId}/history");
        Assert.Contains(history!.EquipmentHistory, h => h.Contains(workOrder.WorkOrderNo));
        // 紐付けのない稼働は履歴に出ない（別のロットの設備状態を混ぜて見せないため）
        Assert.DoesNotContain(history.EquipmentHistory, h => h.Contains("アイドル"));
        // 状態は日本語で出す（履歴は人が読む前提。CLAUDE.md のUI文言の方針）
        Assert.Contains(history.EquipmentHistory, h => h.Contains("[稼働]"));
    }

    [Fact]
    public async Task OEEを三要素で算出し紐付けのない稼働は対象外にする()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var equipment = await CreateEquipmentAsync(admin);
        var other = await admin.PostAsJsonAsync("/api/equipments",
            new EquipmentRequest("EQ-02", "検査機", null, EquipmentStatus.Available,
                MaintenanceType.Calendar, null, null));
        other.EnsureSuccessStatusCode();
        var otherEquipment = (await other.Content.ReadFromJsonAsync<EquipmentResponse>())!;

        // 工順は1段目が作業30分/個、2段目が15分/個（Phase3TestData）
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var first = order.WorkOrders[0];
        var second = order.WorkOrders[1];

        // 実行時刻に依存しないよう固定日で組み立てる（製造日の境界をまたがない10時台）
        var day = new DateOnly(2026, 1, 20);
        DateTimeOffset At(int hour) =>
            new(day.ToDateTime(new TimeOnly(hour, 0)),
                TimeZoneInfo.Local.GetUtcOffset(day.ToDateTime(new TimeOnly(hour, 0))));

        // 同じ設備の同じ時間帯に2つの作業指示が紐づく（まとめ処理）。按分して二重に数えない
        foreach (var workOrderId in new[] { first.Id, second.Id })
        {
            (await admin.PostAsJsonAsync("/api/equipment-logs",
                    new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running,
                        At(10), At(16), null, null, workOrderId)))
                .EnsureSuccessStatusCode();
        }
        (await admin.PostAsJsonAsync("/api/equipment-logs",
                new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Stopped,
                    At(16), At(18), "材料待ち", null)))
            .EnsureSuccessStatusCode();

        // 作業指示に紐づかない稼働（EQ-02）は性能・良品率を出せない
        (await admin.PostAsJsonAsync("/api/equipment-logs",
                new EquipmentLogRequest(otherEquipment.Id, EquipmentLogStatus.Running,
                    At(10), At(14), null, null)))
            .EnsureSuccessStatusCode();

        (await admin.PostAsJsonAsync($"/api/work-orders/{first.Id}/production-records",
                new ProductionRecordRequest(8m, 2m, At(10), At(16), ctx.ProductLocationId, false)))
            .EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/work-orders/{second.Id}/production-records",
                new ProductionRecordRequest(10m, 0m, At(10), At(16), ctx.ProductLocationId, false)))
            .EnsureSuccessStatusCode();

        var rows = await admin.GetFromJsonAsync<List<EquipmentOeeRow>>("/api/oee");
        var press = Assert.Single(rows!, r => r.AssetNo == "EQ-01");

        // 負荷14h（稼働6h×2＋停止2h）に対し稼働12h
        Assert.Equal(14m, press.LoadHours);
        Assert.Equal(12m, press.RunningHours);
        Assert.Equal(85.71m, press.AvailabilityRate);

        // 重なる2区間は按分され、紐づいた稼働は実時間の6hに収まる（12hにならない）
        Assert.Equal(6m, press.CoveredRunningHours);
        Assert.Equal(50m, press.CoverageRate);

        // 理論時間 30分×10個 + 15分×10個 = 450分 ÷ 紐づいた稼働360分
        Assert.Equal(20m, press.ProducedQuantity);
        Assert.Equal(18m, press.GoodQuantity);
        Assert.Equal(125m, press.PerformanceRate);
        Assert.Equal(90m, press.QualityRate);
        Assert.Equal(96.42m, press.Oee);

        // 紐付けのない稼働だけの設備は、0%ではなくnullで返す
        var inspector = Assert.Single(rows!, r => r.AssetNo == "EQ-02");
        Assert.Equal(100m, inspector.AvailabilityRate);
        Assert.Equal(0m, inspector.CoverageRate);
        Assert.Null(inspector.PerformanceRate);
        Assert.Null(inspector.QualityRate);
        Assert.Null(inspector.Oee);
    }

    [Fact]
    public async Task 稼働サマリを製造日の期間で絞り込める()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        // 製造日の境界（既定6時）を避けるため、どちらもローカル10時に始める。
        // 実行時刻に依存しない固定日で組み立てる（現在時刻から相対に取ると、
        // 境界前に走らせたときだけ前日へ寄って落ちる）
        var oldDay = new DateOnly(2026, 1, 10);
        var newDay = new DateOnly(2026, 1, 20);
        DateTimeOffset At(DateOnly day, int hour) =>
            new(day.ToDateTime(new TimeOnly(hour, 0)), TimeZoneInfo.Local.GetUtcOffset(
                day.ToDateTime(new TimeOnly(hour, 0))));

        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running,
                At(oldDay, 10), At(oldDay, 12), null, null)))
            .EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running,
                At(newDay, 10), At(newDay, 16), null, null)))
            .EnsureSuccessStatusCode();

        // 省略時は従来どおり全期間（2+6時間）
        var all = await admin.GetFromJsonAsync<List<EquipmentUtilizationRow>>("/api/equipment-logs/summary");
        Assert.Equal(8m, Assert.Single(all!).RunningHours);

        // 期間を指定すると、その製造日に始まった稼働だけを集計する
        var narrowed = await admin.GetFromJsonAsync<List<EquipmentUtilizationRow>>(
            $"/api/equipment-logs/summary?from={newDay:yyyy-MM-dd}&to={newDay:yyyy-MM-dd}");
        Assert.Equal(6m, Assert.Single(narrowed!).RunningHours);

        // 稼働のない期間は行ごと出ない（0時間の設備を並べない）
        var empty = await admin.GetFromJsonAsync<List<EquipmentUtilizationRow>>(
            "/api/equipment-logs/summary?from=2026-02-01&to=2026-02-01");
        Assert.Empty(empty!);
    }

    [Fact]
    public async Task 設備イベントで収集する設備には稼働記録を手で登録できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        Assert.False(equipment.CollectsEvents);
        var start = DateTimeOffset.Now.AddHours(-4);

        // フラグを立てる前の手入力は通り、記録元は手入力になる
        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running, start, start.AddHours(1), null, null)))
            .EnsureSuccessStatusCode();

        var updated = await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}",
            new EquipmentRequest(equipment.AssetNo, equipment.Name, equipment.Site, equipment.Status,
                equipment.MaintenanceType, equipment.MaintenanceThreshold, equipment.MaintenanceParts,
                CollectsEvents: true));
        updated.EnsureSuccessStatusCode();
        Assert.True((await updated.Content.ReadFromJsonAsync<EquipmentResponse>())!.CollectsEvents);

        // 立てた後は、手で区間を足すと同じ時間を二重に数えるので拒否する
        var rejected = await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running, start.AddHours(1), start.AddHours(2), null, null));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("EQ-01", await rejected.Content.ReadAsStringAsync());

        var logs = await admin.GetFromJsonAsync<PagedResult<EquipmentLogResponse>>(
            $"/api/equipment-logs?equipmentId={equipment.Id}");
        var log = Assert.Single(logs!.Items);
        Assert.Equal(EquipmentLogSource.Manual, log.Source);
    }

    /// <summary>設備イベントで収集する設備（EQ-01）と、連携API のキーを付けたクライアントを用意する</summary>
    private static async Task<(EquipmentResponse Equipment, HttpClient Gateway)> SetupEventEquipmentAsync(
        ApiFactory factory, HttpClient admin)
    {
        var equipment = await CreateEquipmentAsync(admin);
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}",
            new EquipmentRequest(equipment.AssetNo, equipment.Name, equipment.Site, equipment.Status,
                equipment.MaintenanceType, equipment.MaintenanceThreshold, equipment.MaintenanceParts,
                CollectsEvents: true))).EnsureSuccessStatusCode();
        var (_, created) = await TestAuth.IssueApiKeyAsync(factory, admin, "gateway", MesRoles.Operator);
        return (equipment, TestAuth.CreateApiKeyClient(factory, created.PlainKey));
    }

    private static async Task<EquipmentEventBatchResponse> SendEventsAsync(
        HttpClient gateway, params EquipmentEventRequest[] events)
    {
        var response = await gateway.PostAsJsonAsync("/api/integration/v1/equipment-events",
            new EquipmentEventBatchRequest([.. events]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<EquipmentEventBatchResponse>())!;
    }

    private static async Task<List<EquipmentLogResponse>> LogsAsync(HttpClient admin, int equipmentId) =>
        [.. (await admin.GetFromJsonAsync<PagedResult<EquipmentLogResponse>>(
            $"/api/equipment-logs?equipmentId={equipmentId}&pageSize=100"))!.Items.OrderBy(l => l.Id)];

    [Fact]
    public async Task 設備イベントから稼働記録の区間を組み立て重複と遅着は区間を変えない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, gateway) = await SetupEventEquipmentAsync(factory, admin);
        using var _ = gateway;
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeSeconds()); // PostgreSQL は µs までなので秒に丸める

        // 1つの要求の中で順序が前後していても、発生時刻の順に区間になる
        var first = await SendEventsAsync(gateway,
            new("EQ-01", "e-3", t0.AddHours(2), "Running"),
            new("EQ-01", "e-1", t0, "Running"),
            new("EQ-01", "e-2", t0.AddHours(1), "Stopped", AlarmCode: "A-101"));
        Assert.Equal(3, first.Accepted);
        Assert.Equal([0, 1, 2], first.Results.Select(r => r.Index));

        var logs = await LogsAsync(admin, equipment.Id);
        Assert.Equal(3, logs.Count);
        Assert.All(logs, l => Assert.Equal(EquipmentLogSource.Event, l.Source));
        Assert.Equal([EquipmentLogStatus.Running, EquipmentLogStatus.Stopped, EquipmentLogStatus.Running], logs.Select(l => l.Status));
        Assert.Equal(t0.AddHours(1), logs[0].EndedAt);
        Assert.Null(logs[1].StopCause); // 原因は PLC から来ないので空のまま受ける
        Assert.Null(logs[2].EndedAt);

        // 同じ eventId の送り直しは重複、最後に反映した時刻より前は遅着として拒否、同じ状態の続きは区間を変えない
        var second = await SendEventsAsync(gateway,
            new("EQ-01", "e-2", t0.AddHours(1), "Stopped"),
            new("EQ-01", "e-late", t0.AddMinutes(90), "Setup"),
            new("EQ-01", "e-4", t0.AddHours(3), "Running"));
        Assert.Equal(["Duplicate", "Rejected", "Accepted"], second.Results.Select(r => r.Result));
        Assert.Contains("遅着", second.Results[1].Message);
        Assert.Equal(3, (await LogsAsync(admin, equipment.Id)).Count);

        // Off は開いている区間を閉じるだけ。次の状態で新しい区間が開く
        var third = await SendEventsAsync(gateway,
            new("EQ-01", "e-5", t0.AddHours(4), "Off"),
            new("EQ-01", "e-6", t0.AddHours(5), "Setup"));
        Assert.Equal(2, third.Accepted);
        logs = await LogsAsync(admin, equipment.Id);
        Assert.Equal(4, logs.Count);
        Assert.Equal(t0.AddHours(4), logs[2].EndedAt);
        Assert.Equal(EquipmentLogStatus.Setup, logs[3].Status);
        Assert.Null(logs[3].EndedAt);

        // 閉じた区間は稼働サマリに出る（稼働 2h＋1h、停止 1h。開いている段取りは数えない）
        var row = Assert.Single((await admin.GetFromJsonAsync<List<EquipmentUtilizationRow>>("/api/equipment-logs/summary"))!);
        Assert.Equal(3m, row.RunningHours);
        Assert.Equal(1m, row.StoppedHours);
        Assert.Equal(0m, row.SetupHours);
    }

    [Fact]
    public async Task 設備イベントの不正な件はその件だけを拒否し直した送り直しは採用する()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, gateway) = await SetupEventEquipmentAsync(factory, admin);
        using var _ = gateway;
        (await admin.PostAsJsonAsync("/api/equipments",
            new EquipmentRequest("EQ-09", "手入力の設備", null, EquipmentStatus.Available, MaintenanceType.None, null, null)))
            .EnsureSuccessStatusCode();
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds()); // PostgreSQL は µs までなので秒に丸める

        var result = await SendEventsAsync(gateway,
            new("EQ-01", "bad-state", t0, "Running?"),
            new("NO-SUCH", "x-1", t0, "Running"),
            new("EQ-09", "x-2", t0, "Running"),
            new("EQ-01", "future", DateTimeOffset.UtcNow.AddHours(1), "Running"),
            new("EQ-01", "", t0, "Running"),
            new("EQ-01", "wo-half", t0, "Running", WorkOrderNo: "MO-1"));
        Assert.Equal(0, result.Accepted);
        Assert.Equal(6, result.Rejected);
        Assert.Contains("NO-SUCH", result.Results[1].Message);
        Assert.Contains("EQ-09", result.Results[2].Message);
        Assert.Empty(await LogsAsync(admin, equipment.Id));

        // 拒否した eventId は、直して送り直せば判定し直して採用する
        var retried = await SendEventsAsync(gateway, new EquipmentEventRequest("EQ-01", "bad-state", t0, "Running"));
        Assert.Equal(1, retried.Accepted);
        Assert.Single(await LogsAsync(admin, equipment.Id));

        // 空の要求は要求ごと 400、キーなしは 401
        Assert.Equal(HttpStatusCode.BadRequest, (await gateway.PostAsJsonAsync("/api/integration/v1/equipment-events",
            new EquipmentEventBatchRequest([]))).StatusCode);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/integration/v1/equipment-events",
            new EquipmentEventBatchRequest([new("EQ-01", "x", t0, "Running")]))).StatusCode);

        // 連携API の文書に載る
        var document = await anonymous.GetStringAsync("/openapi/integration-v1.json");
        Assert.Contains("/api/integration/v1/equipment-events", document);
    }

    [Fact]
    public async Task 設備イベントは着手中の作業指示が1件のときだけ紐付け指定があればそれを使う()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, gateway) = await SetupEventEquipmentAsync(factory, admin);
        using var _ = gateway;
        var ctx = await Phase3TestData.SetupAsync(admin);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var (wo1, wo2) = (order.WorkOrders[0], order.WorkOrders[1]);
        foreach (var wo in new[] { wo1, wo2 })
        {
            (await admin.PutAsJsonAsync($"/api/work-orders/{wo.Id}/dispatch", new DispatchRequest(null, equipment.Id, 1)))
                .EnsureSuccessStatusCode();
        }
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds()); // PostgreSQL は µs までなので秒に丸める

        // 割り当てただけ（未着手）では紐付けない
        await SendEventsAsync(gateway, new EquipmentEventRequest("EQ-01", "w-1", t0, "Setup"));
        // 着手中が1件なら紐付ける
        (await admin.PostAsync($"/api/work-orders/{wo1.Id}/start", null)).EnsureSuccessStatusCode();
        await SendEventsAsync(gateway, new EquipmentEventRequest("EQ-01", "w-2", t0.AddMinutes(30), "Running"));
        // 着手中が2件になったら推測しない
        (await admin.PostAsync($"/api/work-orders/{wo2.Id}/start", null)).EnsureSuccessStatusCode();
        await SendEventsAsync(gateway, new EquipmentEventRequest("EQ-01", "w-3", t0.AddMinutes(60), "Idle"));
        // 指定があればそれを使い、見つからなければ紐付けずに採用して知らせる
        var specified = await SendEventsAsync(gateway,
            new("EQ-01", "w-4", t0.AddMinutes(90), "Running", WorkOrderNo: wo2.OrderNo, OperationSeq: wo2.RoutingSequence),
            new("EQ-01", "w-5", t0.AddMinutes(120), "Setup", WorkOrderNo: "NO-SUCH", OperationSeq: 1));
        Assert.Equal(2, specified.Accepted);
        Assert.Null(specified.Results[0].Message);
        Assert.Contains("NO-SUCH", specified.Results[1].Message);

        var logs = await LogsAsync(admin, equipment.Id);
        Assert.Equal([null, wo1.Id, null, wo2.Id, null], logs.Select(l => l.WorkOrderId));
    }

    [Fact]
    public async Task 設備イベントの停止原因はアラーム番号で引き引けなければ後から追記する()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, gateway) = await SetupEventEquipmentAsync(factory, admin);
        using var _ = gateway;
        (await admin.PostAsJsonAsync("/api/equipment-alarm-codes", new EquipmentAlarmCodeRequest(null, "A-101", "材料切れ")))
            .EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/equipment-alarm-codes", new EquipmentAlarmCodeRequest(equipment.Id, "A-102", "金型の温度異常")))
            .EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/equipment-alarm-codes", new EquipmentAlarmCodeRequest(null, "A-102", "共通の原因")))
            .EnsureSuccessStatusCode();
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds());

        await SendEventsAsync(gateway,
            new("EQ-01", "s-1", t0, "Stopped", AlarmCode: "A-101"),
            new("EQ-01", "s-2", t0.AddMinutes(10), "Failure", AlarmCode: "A-102"),
            new("EQ-01", "s-3", t0.AddMinutes(20), "Stopped", AlarmCode: "Z-999"),
            new("EQ-01", "s-4", t0.AddMinutes(30), "Running", AlarmCode: "A-101"));
        var logs = await LogsAsync(admin, equipment.Id);
        // 共通の定義、設備ごとの定義（共通に勝つ）、引けない番号は空、稼働には原因を入れない
        Assert.Equal(["材料切れ", "金型の温度異常", null, null], logs.Select(l => l.StopCause));

        // 原因未入力の絞り込みには、原因の無い停止・故障だけが出る
        var missing = await admin.GetFromJsonAsync<PagedResult<EquipmentLogResponse>>("/api/equipment-logs?missingCause=true");
        var target = Assert.Single(missing!.Items);
        Assert.Equal(logs[2].Id, target.Id);

        // 後から原因を入れられる（イベントで収集する設備でも）。稼働の区間には入れられない
        var updated = await admin.PutAsJsonAsync($"/api/equipment-logs/{target.Id}/stop-cause",
            new EquipmentLogStopCauseRequest("チョコ停（ワーク詰まり）"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("チョコ停（ワーク詰まり）", (await updated.Content.ReadFromJsonAsync<EquipmentLogResponse>())!.StopCause);
        Assert.Empty((await admin.GetFromJsonAsync<PagedResult<EquipmentLogResponse>>("/api/equipment-logs?missingCause=true"))!.Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/equipment-logs/{logs[3].Id}/stop-cause",
            new EquipmentLogStopCauseRequest("原因"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/equipment-logs/99999/stop-cause",
            new EquipmentLogStopCauseRequest("原因"))).StatusCode);

        // 追記は変更前後を監査ログに残す
        var audits = await admin.GetFromJsonAsync<PagedResult<MesApp.Core.Contracts.Audit.AuditLogResponse>>(
            "/api/audit-logs?action=UpdateStopCause");
        Assert.Contains(audits!.Items, a => a.Action == "UpdateStopCause" && a.TargetId == target.Id.ToString()
            && a.Detail!.Contains("\"after\":\"チョコ停（ワーク詰まり）\""));  // 変更前は空（null は省かれる）
    }

    [Fact]
    public async Task 設備の今の状態は開いた区間と受信の途絶を返す()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, gateway) = await SetupEventEquipmentAsync(factory, admin);
        using var _ = gateway;
        var manual = await (await admin.PostAsJsonAsync("/api/equipments",
                new EquipmentRequest("EQ-02", "検査機", null, EquipmentStatus.Available, MaintenanceType.None, null, null)))
            .Content.ReadFromJsonAsync<EquipmentResponse>();
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds());

        // 収集する設備で一度も受けていなければ途絶、手入力の設備は途絶を判定しない
        var before = (await admin.GetFromJsonAsync<List<EquipmentCurrentStatusRow>>("/api/equipment-logs/current"))!;
        Assert.Equal(["EQ-01", "EQ-02"], before.Select(r => r.AssetNo));
        Assert.Null(before[0].Status);
        Assert.True(before[0].EventsSilent);
        Assert.False(before[1].EventsSilent);

        // 開いている区間の状態が出る（手入力の終了時刻なしの区間も、イベントの区間も）
        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(manual!.Id, EquipmentLogStatus.Setup, t0, null, null, null))).EnsureSuccessStatusCode();
        await SendEventsAsync(gateway,
            new("EQ-01", "n-1", t0, "Running"),
            new("EQ-01", "n-2", t0.AddMinutes(30), "Stopped", AlarmCode: "A-1"));
        var after = (await admin.GetFromJsonAsync<List<EquipmentCurrentStatusRow>>("/api/equipment-logs/current"))!;
        Assert.Equal(EquipmentLogStatus.Stopped, after[0].Status);
        Assert.Equal(t0.AddMinutes(30), after[0].StartedAt);
        Assert.InRange(after[0].ElapsedMinutes!.Value, 29m, 32m);
        Assert.NotNull(after[0].LastEventReceivedAt);
        Assert.False(after[0].EventsSilent);
        Assert.Equal(EquipmentLogStatus.Setup, after[1].Status);
        Assert.Null(after[1].LastEventReceivedAt);

        // 最後の受信から設定の時間（既定10分）より長く経つと途絶
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MesApp.Infrastructure.MesAppDbContext>();
            foreach (var row in db.EquipmentEvents.ToList())
            {
                row.ReceivedAt = DateTimeOffset.UtcNow.AddMinutes(-11);
            }
            await db.SaveChangesAsync();
        }
        var silent = (await admin.GetFromJsonAsync<List<EquipmentCurrentStatusRow>>("/api/equipment-logs/current"))!;
        Assert.True(silent[0].EventsSilent);

        // 作業区で絞れる（どの設備も作業区に置いていないので空）
        Assert.Empty((await admin.GetFromJsonAsync<List<EquipmentCurrentStatusRow>>("/api/equipment-logs/current?workCenterId=9999"))!);
    }

    [Fact]
    public async Task 同じ設備への設備イベントが同時に届いても開いた区間は1つになる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (equipment, gateway) = await SetupEventEquipmentAsync(factory, admin);
        using var _ = gateway;
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds()); // PostgreSQL は µs までなので秒に丸める

        var states = new[] { "Running", "Stopped", "Setup", "Idle", "Failure", "Running" };
        var sends = states.Select((state, i) => gateway.PostAsJsonAsync("/api/integration/v1/equipment-events",
            new EquipmentEventBatchRequest([new("EQ-01", $"c-{i}", t0.AddMinutes(i), state)])));
        var responses = await Task.WhenAll(sends);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var logs = await LogsAsync(admin, equipment.Id);
        Assert.Single(logs, l => l.EndedAt is null);
        // 区間どうしは隙間も重なりもなく続く（同時に閉じ・開きが走って二重に開くことがない）
        var ordered = logs.OrderBy(l => l.StartedAt).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            Assert.Equal(ordered[i - 1].EndedAt, ordered[i].StartedAt);
        }
    }

    [Fact]
    public async Task 設備稼働ログの記録と稼働サマリを取得できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        var start = DateTimeOffset.Now.AddHours(-8);

        // 稼働6時間・故障2時間（停止原因必須）
        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running, start, start.AddHours(6), null, null)))
            .EnsureSuccessStatusCode();
        var noCause = await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Failure,
                start.AddHours(6), start.AddHours(8), null, null));
        Assert.Equal(HttpStatusCode.BadRequest, noCause.StatusCode);
        (await admin.PostAsJsonAsync("/api/equipment-logs",
            new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Failure,
                start.AddHours(6), start.AddHours(8), "モーター過熱", null)))
            .EnsureSuccessStatusCode();

        // サマリ（E-20-10-03）：稼働率 = 6 / 8 = 75%
        var summary = await admin.GetFromJsonAsync<List<EquipmentUtilizationRow>>("/api/equipment-logs/summary");
        var row = Assert.Single(summary!);
        Assert.Equal(6m, row.RunningHours);
        Assert.Equal(2m, row.FailureHours);
        Assert.Equal(1, row.FailureCount);
        Assert.Equal(75m, row.UtilizationRate);
    }

    [Fact]
    public async Task 保全計画から指示発行実績登録で計画まで完了する()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        // 計画作成（E-30-10）
        var planCreated = await admin.PostAsJsonAsync("/api/maintenance-plans",
            new MaintenancePlanRequest(equipment.Id, MaintenanceCategory.Periodic, 2026,
                DateOnly.FromDateTime(DateTime.Today).AddDays(7), 90, "定期点検"));
        Assert.Equal(HttpStatusCode.Created, planCreated.StatusCode);
        var plan = await planCreated.Content.ReadFromJsonAsync<MaintenancePlanResponse>();

        // 指示作成（E-30-20-01）→ 計画は指示発行済みへ
        var orderCreated = await admin.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(equipment.Id, null, plan!.Id, null,
                plan.ScheduledDate, MaintenanceRequestType.Planned, null));
        Assert.Equal(HttpStatusCode.Created, orderCreated.StatusCode);
        var order = await orderCreated.Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        Assert.StartsWith("MT", order!.OrderNo);
        var planAfterOrder = await admin.GetFromJsonAsync<MaintenancePlanResponse>(
            $"/api/maintenance-plans/{plan.Id}");
        Assert.Equal(MaintenancePlanStatus.Ordered, planAfterOrder!.Status);

        // 実績登録（E-40-30-01）→ 指示完了・計画完了
        var recorded = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-2), DateTimeOffset.Now,
                "ベルト×1", "ベルト交換・給油実施", null));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        var completed = await recorded.Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        Assert.Equal(MaintenanceOrderStatus.Completed, completed!.Status);
        Assert.Single(completed.Records);
        var planAfterRecord = await admin.GetFromJsonAsync<MaintenancePlanResponse>(
            $"/api/maintenance-plans/{plan.Id}");
        Assert.Equal(MaintenancePlanStatus.Completed, planAfterRecord!.Status);
    }

    [Fact]
    public async Task 保全中の設備は差立で割り当てられず保全実績の登録で稼働可能へ戻る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var released = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var workOrderId = released.WorkOrders[0].Id;

        // 保全担当が設備を保全中にする
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}",
            new EquipmentRequest("EQ-01", "プレス機", "第1工場", EquipmentStatus.UnderMaintenance,
                MaintenanceType.Calendar, 90m, "金型・ベルト"))).EnsureSuccessStatusCode();

        // 保全中の設備には割り当てられない
        var rejected = await admin.PutAsJsonAsync($"/api/work-orders/{workOrderId}/dispatch",
            new DispatchRequest(null, equipment.Id, 1));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("保全中", await rejected.Content.ReadAsStringAsync());

        // 保全実績を登録すると指示が完了し、設備は稼働可能へ戻る
        var order = await (await admin.PostAsJsonAsync("/api/maintenance-orders",
                new MaintenanceOrderCreateRequest(equipment.Id, null, null, null,
                    DateOnly.FromDateTime(DateTime.Today), MaintenanceRequestType.Planned, null)))
            .Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        (await admin.PostAsJsonAsync($"/api/maintenance-orders/{order!.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now,
                null, "ベルト交換", null))).EnsureSuccessStatusCode();
        var restored = await admin.GetFromJsonAsync<EquipmentResponse>($"/api/equipments/{equipment.Id}");
        Assert.Equal(EquipmentStatus.Available, restored!.Status);

        var dispatched = await admin.PutAsJsonAsync($"/api/work-orders/{workOrderId}/dispatch",
            new DispatchRequest(null, equipment.Id, 1));
        Assert.Equal(HttpStatusCode.OK, dispatched.StatusCode);

        // 割当済みの設備が停止しても、同じ設備のまま着手順を変える差立は通る
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}",
            new EquipmentRequest("EQ-01", "プレス機", "第1工場", EquipmentStatus.Stopped,
                MaintenanceType.Calendar, 90m, "金型・ベルト"))).EnsureSuccessStatusCode();
        var reordered = await admin.PutAsJsonAsync($"/api/work-orders/{workOrderId}/dispatch",
            new DispatchRequest(null, equipment.Id, 2));
        Assert.Equal(HttpStatusCode.OK, reordered.StatusCode);

        // 停止中の設備は保全実績を登録しても稼働可能へ上書きしない
        var second = await (await admin.PostAsJsonAsync("/api/maintenance-orders",
                new MaintenanceOrderCreateRequest(equipment.Id, null, null, null,
                    DateOnly.FromDateTime(DateTime.Today), MaintenanceRequestType.Planned, null)))
            .Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        (await admin.PostAsJsonAsync($"/api/maintenance-orders/{second!.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now,
                null, "点検のみ", null))).EnsureSuccessStatusCode();
        var stillStopped = await admin.GetFromJsonAsync<EquipmentResponse>($"/api/equipments/{equipment.Id}");
        Assert.Equal(EquipmentStatus.Stopped, stillStopped!.Status);
    }

    [Fact]
    public async Task 設備マスタの状態が変わると画面CSV保全実績のどの経路でもWebhookを1件積む()
    {
        // equipment.status-changed（docs-dev/ApsIntegrationTasks.md APSI-06）。関連アプリ APS が再計画のきっかけにする
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        await TestAuth.SubscribeWebhooksAsync(admin);
        var equipment = await CreateEquipmentAsync(admin);
        // 登録は変化ではないので積まない
        Assert.Empty(await TestAuth.QueuedWebhooksAsync(factory));

        // 画面：保全中へ。状態を変えない更新は積まない
        var underMaintenance = new EquipmentRequest("EQ-01", "プレス機", "第1工場", EquipmentStatus.UnderMaintenance,
            MaintenanceType.Calendar, 90m, "金型・ベルト");
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}", underMaintenance)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"/api/equipments/{equipment.Id}", underMaintenance with { Name = "プレス機1" })).EnsureSuccessStatusCode();

        // 保全実績：保全中を稼働可能に戻す
        var order = await (await admin.PostAsJsonAsync("/api/maintenance-orders",
                new MaintenanceOrderCreateRequest(equipment.Id, null, null, null,
                    DateOnly.FromDateTime(DateTime.Today), MaintenanceRequestType.Planned, null)))
            .Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        (await admin.PostAsJsonAsync($"/api/maintenance-orders/{order!.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now,
                null, "ベルト交換", null))).EnsureSuccessStatusCode();

        // マスタCSV：停止中へ（検証のみは積まない）
        const string csv = "AssetNo,Name,Status\nEQ-01,プレス機1,Stopped\n";
        Assert.True((await Phase3TestData.ImportCsvAsync(admin, "masters/csv/equipments", csv, dryRun: true)).Succeeded);
        Assert.True((await Phase3TestData.ImportCsvAsync(admin, "masters/csv/equipments", csv)).Succeeded);

        var queued = (await TestAuth.QueuedWebhooksAsync(factory))
            .Where(q => q.Type == WebhookEventTypes.EquipmentStatusChanged).ToList();
        Assert.Equal(
        [
            ("Available", "UnderMaintenance", "Manual"),
            ("UnderMaintenance", "Available", "Maintenance"),
            ("Available", "Stopped", "MasterCsv"),
        ], queued.Select(q => (q.Data.GetProperty("fromStatus").GetString(), q.Data.GetProperty("toStatus").GetString(),
            q.Data.GetProperty("source").GetString())));
        Assert.All(queued, q => Assert.Equal("EQ-01", q.Data.GetProperty("equipmentAssetNo").GetString()));
        Assert.Contains("EQ-01", queued[0].Summary);
    }

    [Fact]
    public async Task 指示発行済みの保全計画は指示を取り消すまで取消できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);

        var plan = await (await admin.PostAsJsonAsync("/api/maintenance-plans",
                new MaintenancePlanRequest(equipment.Id, MaintenanceCategory.Periodic, 2026,
                    DateOnly.FromDateTime(DateTime.Today).AddDays(7), 90, "定期点検")))
            .Content.ReadFromJsonAsync<MaintenancePlanResponse>();
        var order = await (await admin.PostAsJsonAsync("/api/maintenance-orders",
                new MaintenanceOrderCreateRequest(equipment.Id, null, plan!.Id, null,
                    plan.ScheduledDate, MaintenanceRequestType.Planned, null)))
            .Content.ReadFromJsonAsync<MaintenanceOrderResponse>();

        // 指示発行済みの計画は取り消せず、指示も計画もそのまま残る
        var rejected = await admin.PostAsync($"/api/maintenance-plans/{plan.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("先に保全指示を取り消してください", await rejected.Content.ReadAsStringAsync());
        var planAfterReject = await admin.GetFromJsonAsync<MaintenancePlanResponse>(
            $"/api/maintenance-plans/{plan.Id}");
        Assert.Equal(MaintenancePlanStatus.Ordered, planAfterReject!.Status);

        // 指示を取り消すと計画は計画中へ戻り、計画を取り消せる
        var orderCanceled = await admin.PostAsync($"/api/maintenance-orders/{order!.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, orderCanceled.StatusCode);
        var planCanceled = await admin.PostAsync($"/api/maintenance-plans/{plan.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, planCanceled.StatusCode);
        var planAfterCancel = await planCanceled.Content.ReadFromJsonAsync<MaintenancePlanResponse>();
        Assert.Equal(MaintenancePlanStatus.Canceled, planAfterCancel!.Status);
    }

    [Fact]
    public async Task 突発の保全依頼は作業者も起票できるが計画保全と保全実績は保全ロールのみ()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        using var operator_ = await TestAuth.CreateUserClientAsync(
            factory, admin, "operator1", "Passw0rd123", MesRoles.Operator);

        // 突発依頼（E-30-30-01）は作業者も可
        var spot = await operator_.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(equipment.Id, null, null, null, null,
                MaintenanceRequestType.Spot, "異音がする"));
        Assert.Equal(HttpStatusCode.Created, spot.StatusCode);

        // 計画保全は保全ロールのみ
        var planned = await operator_.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(equipment.Id, null, null, null, null,
                MaintenanceRequestType.Planned, null));
        Assert.Equal(HttpStatusCode.Forbidden, planned.StatusCode);

        // 保全計画の作成も保全ロールのみ
        var plan = await operator_.PostAsJsonAsync("/api/maintenance-plans",
            new MaintenancePlanRequest(equipment.Id, MaintenanceCategory.Periodic, 2026, null, null, null));
        Assert.Equal(HttpStatusCode.Forbidden, plan.StatusCode);

        // 保全実績の登録は保全ロールのみ（在庫の引落し・設備の復帰・寿命のリセットを動かすため）。単票もCSVも同じ
        var order = await spot.Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        var record = await operator_.PostAsJsonAsync($"/api/maintenance-orders/{order!.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now, null, "点検完了", null));
        Assert.Equal(HttpStatusCode.Forbidden, record.StatusCode);
        var csv = await Phase3TestData.PostActualCsvAsync(operator_, "maintenance-records", $"""
            MaintenanceNo,StartedAt
            {order.OrderNo},2026-09-24 09:00
            """);
        Assert.Equal(HttpStatusCode.Forbidden, csv.StatusCode);
        var unchanged = await admin.GetFromJsonAsync<MaintenanceOrderResponse>($"/api/maintenance-orders/{order.Id}");
        Assert.Equal(MaintenanceOrderStatus.Instructed, unchanged!.Status);
    }

    [Fact]
    public async Task 治工具の利用実績から寿命警告と要交換を検出できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var tool = await CreateToolAsync(admin, lifeCount: 1000);

        // 850回使用 → 85%で警告（E-60-20-02）
        (await admin.PostAsJsonAsync("/api/tool-usages",
            new ToolUsageRequest(tool.Id, null, 850, null))).EnsureSuccessStatusCode();
        var status1 = await admin.GetFromJsonAsync<List<ToolLifeStatusRow>>("/api/tool-usages/life-status");
        var row1 = Assert.Single(status1!);
        Assert.Equal(850, row1.CumulativeCount);
        Assert.Equal(85m, row1.LifeUsageRate);
        Assert.True(row1.IsWarning);
        Assert.False(row1.IsLifeReached);

        // さらに200回 → 105%で要交換
        (await admin.PostAsJsonAsync("/api/tool-usages",
            new ToolUsageRequest(tool.Id, null, 200, null))).EnsureSuccessStatusCode();
        var status2 = await admin.GetFromJsonAsync<List<ToolLifeStatusRow>>("/api/tool-usages/life-status?alertOnly=true");
        var row2 = Assert.Single(status2!);
        Assert.True(row2.IsLifeReached);
    }

    [Fact]
    public async Task 治工具メンテナンス完了で寿命カウンタがリセットされる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var tool = await CreateToolAsync(admin, lifeCount: 1000);
        (await admin.PostAsJsonAsync("/api/tool-usages",
            new ToolUsageRequest(tool.Id, null, 900, null))).EnsureSuccessStatusCode();

        // 治工具メンテ指示（E-60-30-01）→ 実績登録（寿命リセット指定）
        var orderCreated = await admin.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(null, tool.Id, null, null, null,
                MaintenanceRequestType.Spot, "再研磨"));
        var order = await orderCreated.Content.ReadFromJsonAsync<MaintenanceOrderResponse>();
        var recorded = await admin.PostAsJsonAsync($"/api/maintenance-orders/{order!.Id}/record",
            new MaintenanceRecordRequest(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now,
                null, "再研磨実施", null, ResetToolLife: true));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);

        // 寿命カウンタは0に戻る
        var status = await admin.GetFromJsonAsync<List<ToolLifeStatusRow>>("/api/tool-usages/life-status");
        var row = Assert.Single(status!);
        Assert.Equal(0, row.CumulativeCount);
        Assert.NotNull(row.LifeResetAt);
        Assert.False(row.IsLifeReached);

        // リセット後の新しい利用実績のみ累計される
        (await admin.PostAsJsonAsync("/api/tool-usages",
            new ToolUsageRequest(tool.Id, null, 100, null))).EnsureSuccessStatusCode();
        var after = await admin.GetFromJsonAsync<List<ToolLifeStatusRow>>("/api/tool-usages/life-status");
        Assert.Equal(100, after!.Single().CumulativeCount);
    }

    [Fact]
    public async Task 設備と治工具の両方指定または未指定の保全指示は作成できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var equipment = await CreateEquipmentAsync(admin);
        var tool = await CreateToolAsync(admin);

        var both = await admin.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(equipment.Id, tool.Id, null, null, null,
                MaintenanceRequestType.Spot, null));
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);

        var neither = await admin.PostAsJsonAsync("/api/maintenance-orders",
            new MaintenanceOrderCreateRequest(null, null, null, null, null,
                MaintenanceRequestType.Spot, null));
        Assert.Equal(HttpStatusCode.BadRequest, neither.StatusCode);
    }

    // ---- Webhook の発行（Spec.md 3.8 Webhook。docs-dev/WebhookTasks.md WHK-03） ----

    [Fact]
    public async Task 設備の停止は手入力でも設備イベントでもWebhookの送信待ちに積まれ_稼働では積まれない()
    {
        // 手入力（終わった区間を後から登録する）
        using (var factory = new ApiFactory())
        {
            using var admin = await TestAuth.CreateAdminClientAsync(factory);
            var equipment = await CreateEquipmentAsync(admin);
            await TestAuth.SubscribeWebhooksAsync(admin, WebhookEventTypes.EquipmentStopped);
            var start = DateTimeOffset.Now.AddHours(-2);
            (await admin.PostAsJsonAsync("/api/equipment-logs", new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Running,
                start, start.AddHours(1), null, null, null))).EnsureSuccessStatusCode();
            (await admin.PostAsJsonAsync("/api/equipment-logs", new EquipmentLogRequest(equipment.Id, EquipmentLogStatus.Stopped,
                start.AddHours(1), start.AddHours(2), "材料切れ", null, null))).EnsureSuccessStatusCode();

            var stopped = Assert.Single(await TestAuth.QueuedWebhooksAsync(factory));
            Assert.Equal(WebhookEventTypes.EquipmentStopped, stopped.Type);
            Assert.Equal("EQ-01", stopped.Data.GetProperty("equipmentAssetNo").GetString());
            Assert.Equal("Stopped", stopped.Data.GetProperty("status").GetString());
            Assert.Equal("材料切れ", stopped.Data.GetProperty("stopCause").GetString());
            Assert.Equal("Manual", stopped.Data.GetProperty("source").GetString());
            Assert.NotEqual(System.Text.Json.JsonValueKind.Null, stopped.Data.GetProperty("endedAt").ValueKind);
            Assert.Contains("材料切れ", stopped.Summary);
        }

        // 設備イベント（区間が開いたとき。原因が引けなければ null で、要約は「原因未入力」）
        using (var factory = new ApiFactory())
        {
            using var admin = await TestAuth.CreateAdminClientAsync(factory);
            var (_, gateway) = await SetupEventEquipmentAsync(factory, admin);
            await TestAuth.SubscribeWebhooksAsync(admin, WebhookEventTypes.EquipmentStopped);
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
            t0 = new DateTimeOffset(t0.Year, t0.Month, t0.Day, t0.Hour, t0.Minute, t0.Second, TimeSpan.Zero);
            await SendEventsAsync(gateway,
                new EquipmentEventRequest("EQ-01", "w-1", t0, "Running"),
                new EquipmentEventRequest("EQ-01", "w-2", t0.AddMinutes(1), "Failure", AlarmCode: "E-99"));

            var failure = Assert.Single(await TestAuth.QueuedWebhooksAsync(factory));
            Assert.Equal("Failure", failure.Data.GetProperty("status").GetString());
            Assert.Equal("Event", failure.Data.GetProperty("source").GetString());
            Assert.Equal("E-99", failure.Data.GetProperty("alarmCode").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, failure.Data.GetProperty("stopCause").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, failure.Data.GetProperty("endedAt").ValueKind);
            Assert.Equal(t0.AddMinutes(1), failure.Data.GetProperty("startedAt").GetDateTimeOffset());
            Assert.Contains("原因未入力", failure.Summary);
        }
    }
}
