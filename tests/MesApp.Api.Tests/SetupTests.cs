using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MesApp.Api.Services;
using MesApp.Client.Web.Layout;
using MesApp.Client.Web.Shared;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Audit;
using MesApp.Core.Contracts.Auth;
using MesApp.Core.Contracts.Common;
using MesApp.Core.Contracts.Execution;
using MesApp.Core.Contracts.Inventory;
using MesApp.Core.Contracts.Masters;
using MesApp.Core.Contracts.Onboarding;
using MesApp.Core.Contracts.Production;
using MesApp.Core.Contracts.Setup;
using MesApp.Core.Contracts.Users;
using MesApp.Core.Entities;
using MesApp.Core.Onboarding;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MesApp.Api.Tests;

public class SetupTests
{
    [Fact]
    public async Task 初期状態ではセットアップが必要と返る()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var status = await client.GetFromJsonAsync<SetupStatusResponse>("/api/setup/status");

        Assert.NotNull(status);
        Assert.True(status.SetupRequired);
    }

    [Fact]
    public async Task 初期管理者を作成でき_二回目は409になる()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var request = new InitializeRequest("admin", "Passw0rd123", "管理者");
        var first = await client.PostAsJsonAsync("/api/setup/initialize", request);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);

        var status = await client.GetFromJsonAsync<SetupStatusResponse>("/api/setup/status");
        Assert.False(status!.SetupRequired);

        var second = await client.PostAsJsonAsync("/api/setup/initialize", request);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task 弱いパスワードでは初期管理者を作成できない()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/setup/initialize", new InitializeRequest("admin", "abc", "管理者"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task パスワードの指定がなければ初期管理者を作らず初期セットアップ画面に任せる(bool legacyGenerate)
    {
        // 誰も値を知らないアカウントを残さないための規約（Spec.md 2.2 E）。
        // 廃止した自動生成の設定（MesAdmin:GeneratePassword）が残っていても作らない（改訂164）
        var settings = new Dictionary<string, string> { ["MesAdmin:UserName"] = "admin" };
        if (legacyGenerate)
        {
            settings["MesAdmin:GeneratePassword"] = "true";
        }
        using var factory = new ApiFactory(settings);
        using var client = factory.CreateClient();

        var status = await client.GetFromJsonAsync<SetupStatusResponse>("/api/setup/status");
        Assert.True(status!.SetupRequired);
    }

    [Fact]
    public async Task 設定したパスワードでシードした初期管理者はパスワード変更まで業務APIを使えない()
    {
        using var factory = new ApiFactory(new Dictionary<string, string>
        {
            ["MesAdmin:UserName"] = "admin",
            ["MesAdmin:Password"] = "Passw0rd123",
        });
        using var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "Passw0rd123"));
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        Assert.True(token.User.MustChangePassword);

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/locations")).StatusCode);
    }

    // ---- 導入ナビ（Spec.md 3.8。docs-dev/OnboardingTasks.md ONB-01）----

    [Fact]
    public async Task 機能の選択は未選択と分かり_保存すると監査ログに変更前後が残る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);

        var initial = (await admin.GetFromJsonAsync<OnboardingSelectionResponse>("/api/onboarding/selection"))!;
        Assert.False(initial.IsSelected);
        Assert.Empty(initial.Features);
        // 未選択なら base の手順だけを返す
        var progress = await ProgressAsync(admin);
        Assert.False(progress.IsSelected);
        Assert.Equal(OnboardingCatalog.StepsFor([OnboardingCatalog.Base]).Select(x => x.Key), progress.Steps.Select(x => x.Key));

        // base を外した保存・定義に無いキーは断り、何も保存しない
        Assert.Equal(HttpStatusCode.BadRequest, (await SelectAsync(admin, "materials")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SelectAsync(admin, "base", "unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SelectAsync(admin, "base", null!)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SelectAsync(admin)).StatusCode);
        Assert.False((await admin.GetFromJsonAsync<OnboardingSelectionResponse>("/api/onboarding/selection"))!.IsSelected);

        // 送った順・重複によらず、定義の順で返る
        var saved = await SelectAsync(admin, "shipping", "base", "materials", "base");
        saved.EnsureSuccessStatusCode();
        Assert.Equal(["base", "materials", "shipping"], (await saved.Content.ReadFromJsonAsync<OnboardingSelectionResponse>())!.Features);
        (await SelectAsync(admin, "base", "tools")).EnsureSuccessStatusCode();
        var reloaded = (await admin.GetFromJsonAsync<OnboardingSelectionResponse>("/api/onboarding/selection"))!;
        Assert.True(reloaded.IsSelected);
        Assert.Equal(["base", "tools"], reloaded.Features);

        var logs = (await admin.GetFromJsonAsync<PagedResult<AuditLogResponse>>("/api/audit-logs?category=Onboarding"))!;
        Assert.Equal(2, logs.Items.Count);
        using var detail = JsonDocument.Parse(logs.Items[0].Detail!);
        Assert.Equal(["base", "materials", "shipping"], detail.RootElement.GetProperty("before").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["base", "tools"], detail.RootElement.GetProperty("after").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task 機能の選択はシステム管理者だけが変えられ_参照は全ロールができる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);

        foreach (var role in MesRoles.All.Where(r => r != MesRoles.SystemAdmin))
        {
            using var client = await TestAuth.CreateUserClientAsync(factory, admin, $"u-{role}", "Passw0rd123", role);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/onboarding/selection")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/onboarding/progress")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SelectAsync(client, "base")).StatusCode);
        }
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/onboarding/selection")).StatusCode);
    }

    [Fact]
    public async Task 空のDBでは全機能の手順が未完了になる()
    {
        using var factory = new ApiFactory();
        using (var scope = factory.Services.CreateScope())
        {
            // 利用者もいない状態は API から見られない（ログインできない）ので、サービスを直接呼ぶ
            var service = scope.ServiceProvider.GetRequiredService<OnboardingService>();
            Assert.Null(await service.SaveSelectionAsync([.. OnboardingCatalog.Features.Select(f => f.Key)], default));
            var empty = await service.GetProgressAsync(default);

            // 後から足したときだけの手順は出ない。ほかは全部出る（判定の書き忘れがあればここで例外になる）
            Assert.Equal(OnboardingCatalog.Steps.Where(x => !x.OnlyWhenAddedLater).Select(x => x.Key), empty.Steps.Select(x => x.Key));
            Assert.All(empty.Steps, x => Assert.Equal(
                OnboardingCatalog.Steps.Single(d => d.Key == x.Key).IsGuidance ? OnboardingStepStatus.Guidance : OnboardingStepStatus.Incomplete,
                x.Status));
            Assert.All(empty.Steps, x => Assert.Empty(x.Checks));
        }

        // 初期管理者を作ると、利用者がいることを見る手順だけが完了になる
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var progress = await ProgressAsync(admin);
        Assert.Equal(["users", "shipment-judges"],
            progress.Steps.Where(x => x.Status == OnboardingStepStatus.Completed).Select(x => x.Key));
        Assert.Equal(1, Check(progress, "users", OnboardingCatalog.OnlyAdministrators)!.Total);
    }

    [Fact]
    public async Task 画面で入れてもマスタCSVで入れても進み具合は同じになる()
    {
        async Task<string> RunAsync(Func<HttpClient, Task> register)
        {
            using var factory = new ApiFactory();
            using var admin = await TestAuth.CreateAdminClientAsync(factory);
            (await SelectAsync(admin, [.. OnboardingCatalog.Features.Select(f => f.Key)])).EnsureSuccessStatusCode();
            await register(admin);
            return JsonSerializer.Serialize(await ProgressAsync(admin));
        }

        var byScreen = await RunAsync(async admin =>
        {
            await Phase3TestData.SetupAsync(admin);
            await MasterTests.CreateProductAsync(admin, "FG-02", "工順なし", ProductType.Product);
        });
        var byCsv = await RunAsync(async admin =>
        {
            async Task ImportAsync(string kind, string csv) =>
                Assert.Empty((await Phase3TestData.ImportCsvAsync(admin, $"masters/csv/{kind}", csv)).Errors);
            await ImportAsync("processes", "Code,Name,Category\nPR-01,組立,InHouse\n");
            await ImportAsync("locations", "Code,AreaType\nLOC-M,MaterialWarehouse\nLOC-P,ProductWarehouse\n");
            await ImportAsync("products",
                "Code,Name,Unit,Type\nFG-01,完成品,個,Product\nRM-01,部材,個,Material\nFG-02,工順なし,個,Product\n");
            await ImportAsync("bom", "ParentProductCode,ChildProductCode,QuantityPer,MakeOrBuy\nFG-01,RM-01,2,InHouse\n");
            await ImportAsync("routing",
                "ProductCode,Sequence,ProcessCode,StandardWorkMinutes,StandardSetupMinutes\nFG-01,1,PR-01,30,10\nFG-01,2,PR-01,15,5\n");
        });

        Assert.Equal(byScreen, byCsv);
        var progress = JsonSerializer.Deserialize<OnboardingProgressResponse>(byCsv)!;
        Assert.Equal(["processes", "products", "routing", "materials", "bom", "locations", "location-areas", "users", "standard-times", "shipment-judges"],
            progress.Steps.Where(x => x.Status == OnboardingStepStatus.Completed).Select(x => x.Key));
        Assert.Equal(["FG-02"], Codes(progress, "routing", OnboardingCatalog.ProductsWithoutRouting));
    }

    [Fact]
    public async Task 確認には足りないもののコードが挙がり_無効なマスタは数えない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        (await SelectAsync(admin, "base", "materials", "inspection")).EnsureSuccessStatusCode();

        // 無効なマスタだけでは完了にも確認にもならない
        var retired = await MasterTests.CreateProductAsync(admin, "FG-OLD", "廃番", ProductType.Product);
        (await admin.DeleteAsync($"/api/products/{retired.Id}")).EnsureSuccessStatusCode();
        var retiredProcess = await MasterTests.CreateProcessAsync(admin, "PR-OLD", "廃止した工程");
        (await admin.DeleteAsync($"/api/processes/{retiredProcess.Id}")).EnsureSuccessStatusCode();
        var progress = await ProgressAsync(admin);
        Assert.Equal(OnboardingStepStatus.Incomplete, progress.Steps.Single(x => x.Key == "products").Status);
        Assert.Equal(OnboardingStepStatus.Incomplete, progress.Steps.Single(x => x.Key == "processes").Status);
        Assert.Null(Check(progress, "routing", OnboardingCatalog.ProductsWithoutRouting));

        // 製品だけでは部材の手順は完了にならず、無効な部材も数えない
        var retiredMaterial = await MasterTests.CreateProductAsync(admin, "RM-OLD", "廃止した部材", ProductType.Material);
        (await admin.DeleteAsync($"/api/products/{retiredMaterial.Id}")).EnsureSuccessStatusCode();
        var productOnly = await MasterTests.CreateProductAsync(admin, "FG-00", "製品だけ", ProductType.Product);
        progress = await ProgressAsync(admin);
        Assert.Equal(OnboardingStepStatus.Completed, progress.Steps.Single(x => x.Key == "products").Status);
        Assert.Equal(OnboardingStepStatus.Incomplete, progress.Steps.Single(x => x.Key == "materials").Status);
        (await admin.DeleteAsync($"/api/products/{productOnly.Id}")).EnsureSuccessStatusCode();

        // 資格の要る工程と、工順に無い工程順序で消費する部材
        var skill = (await (await admin.PostAsJsonAsync("/api/skills", new SkillRequest("SK-01", "溶接", SkillType.Certification, true)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<SkillResponse>())!;
        var product = await MasterTests.CreateProductAsync(admin, "FG-01", "完成品", ProductType.Product);
        var material = await MasterTests.CreateProductAsync(admin, "RM-01", "部材", ProductType.Material);
        var process = await MasterTests.CreateProcessAsync(admin, "PR-01", "溶接");
        (await admin.PutAsJsonAsync($"/api/products/{product.Id}/routing", new List<RoutingStepRequest>
        {
            new(10, process.Id, 0m, 0m, skill.Id, null, null, null, null),
        })).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"/api/products/{product.Id}/bom", new List<BomItemRequest>
        {
            new(material.Id, 1m, MakeOrBuy.InHouse, null, RoutingSequence: 20),
        })).EnsureSuccessStatusCode();
        for (var i = 1; i <= OnboardingService.MaxCheckItems + 2; i++)
        {
            await MasterTests.CreateProductAsync(admin, $"SF-{i:00}", $"半製品{i}", ProductType.SemiFinished);
        }

        progress = await ProgressAsync(admin);
        // 残りがあっても手順は完了。名前は先頭10件と総数。部材は工順が無くても挙げない
        Assert.Equal(OnboardingStepStatus.Completed, progress.Steps.Single(x => x.Key == "routing").Status);
        var noRouting = Check(progress, "routing", OnboardingCatalog.ProductsWithoutRouting)!;
        Assert.Equal(OnboardingService.MaxCheckItems + 2, noRouting.Total);
        Assert.Equal(Enumerable.Range(1, OnboardingService.MaxCheckItems).Select(i => $"SF-{i:00}"), noRouting.Items.Select(x => x.Code));
        Assert.Equal(new OnboardingCheckItem("RM-01", "部材", "FG-01"),
            Assert.Single(Check(progress, "bom", OnboardingCatalog.MaterialsWithUnknownSequence)!.Items));
        Assert.Equal(new OnboardingCheckItem("PR-01", "溶接", "SK-01"),
            Assert.Single(Check(progress, "routing", OnboardingCatalog.ProcessesWithoutQualifiedUser)!.Items));
        Assert.Equal(["FG-01"], Codes(progress, "inspection-items", OnboardingCatalog.ProductsWithoutFinalInspection));

        // 確認に出た部材のとおり、工程展開も断られる
        var order = (await (await admin.PostAsJsonAsync("/api/manufacturing-orders", new CreateManufacturingOrderRequest(
                product.Id, 1m, null, ManufacturingOrderType.Normal, null, null)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ManufacturingOrderResponse>())!;
        (await admin.PostAsync($"/api/manufacturing-orders/{order.Id}/approve", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync($"/api/manufacturing-orders/{order.Id}/expand", new ExpandRequest(null))).StatusCode);

        // 期限切れの資格・無効な利用者の資格は、資格者に数えない
        var worker = (await (await admin.PostAsJsonAsync("/api/users",
                new CreateUserRequest("worker1", "Passw0rd123", "作業者1", [MesRoles.Operator])))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<UserSummaryResponse>())!;
        async Task GrantAsync(DateOnly expiresOn) => (await admin.PutAsJsonAsync($"/api/users/{worker.Id}/skills",
            new List<UserSkillRequest> { new(skill.Id, null, expiresOn) })).EnsureSuccessStatusCode();
        await GrantAsync(new DateOnly(2020, 1, 1));
        progress = await ProgressAsync(admin);
        Assert.Equal(["PR-01"], Codes(progress, "routing", OnboardingCatalog.ProcessesWithoutQualifiedUser));
        Assert.Null(Check(progress, "users", OnboardingCatalog.OnlyAdministrators));
        await GrantAsync(new DateOnly(2099, 12, 31));
        Assert.Null(Check(await ProgressAsync(admin), "routing", OnboardingCatalog.ProcessesWithoutQualifiedUser));
        (await admin.PutAsJsonAsync($"/api/users/{worker.Id}",
            new UpdateUserRequest("作業者1", [MesRoles.Operator], false))).EnsureSuccessStatusCode();
        Assert.Equal(["PR-01"], Codes(await ProgressAsync(admin), "routing", OnboardingCatalog.ProcessesWithoutQualifiedUser));
    }

    [Fact]
    public async Task baseの手順だけで指図の登録から完了承認まで通り_後から在庫を足すと棚卸の手順が出る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        (await SelectAsync(admin, "base")).EnsureSuccessStatusCode();

        // base の準備の手順にあるものだけを登録する（工程・品目・工順・ロケーション。利用者は初期管理者だけ）
        var process = await MasterTests.CreateProcessAsync(admin, "PR-01", "組立");
        var product = await MasterTests.CreateProductAsync(admin, "FG-01", "完成品", ProductType.Product);
        (await admin.PutAsJsonAsync($"/api/products/{product.Id}/routing", new List<RoutingStepRequest>
        {
            new(10, process.Id, 0m, 0m, null, null, null, null, null),
        })).EnsureSuccessStatusCode();
        var location = (await (await admin.PostAsJsonAsync("/api/locations", new LocationRequest("LOC-P", LocationAreaType.ProductWarehouse, null)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<LocationResponse>())!;
        var progress = await ProgressAsync(admin);
        Assert.All(progress.Steps.Where(x => Definition(x).Phase == OnboardingStepPhase.Preparation && !Definition(x).IsGuidance),
            x => Assert.Equal(OnboardingStepStatus.Completed, x.Status));
        Assert.All(progress.Steps.Where(x => Definition(x).Phase == OnboardingStepPhase.FirstRun),
            x => Assert.Equal(OnboardingStepStatus.Incomplete, x.Status));

        // 進めるたびに、止まっている段階が「確認」に出る
        var order = (await (await admin.PostAsJsonAsync("/api/manufacturing-orders", new CreateManufacturingOrderRequest(
                product.Id, 5m, null, ManufacturingOrderType.Normal, null, null)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ManufacturingOrderResponse>())!;
        progress = await ProgressAsync(admin);
        Assert.Equal(OnboardingStepStatus.Completed, progress.Steps.Single(x => x.Key == "first-order").Status);
        Assert.Equal([order.OrderNo], Codes(progress, "first-expansion", OnboardingCatalog.OrdersAwaitingApproval));

        (await admin.PostAsync($"/api/manufacturing-orders/{order.Id}/approve", null)).EnsureSuccessStatusCode();
        Assert.Equal([order.OrderNo], Codes(await ProgressAsync(admin), "first-expansion", OnboardingCatalog.OrdersAwaitingExpansion));

        var workOrder = Assert.Single((await (await admin.PostAsJsonAsync($"/api/manufacturing-orders/{order.Id}/expand", new ExpandRequest(null)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ManufacturingOrderDetailResponse>())!.WorkOrders);
        progress = await ProgressAsync(admin);
        Assert.Equal(OnboardingStepStatus.Completed, progress.Steps.Single(x => x.Key == "first-expansion").Status);
        Assert.Equal([workOrder.WorkOrderNo], Codes(progress, "first-completion", OnboardingCatalog.WorkOrdersNotStarted));

        (await admin.PostAsync($"/api/work-orders/{workOrder.Id}/start", null)).EnsureSuccessStatusCode();
        Assert.Equal([workOrder.WorkOrderNo], Codes(await ProgressAsync(admin), "first-completion", OnboardingCatalog.WorkOrdersInProgress));

        (await admin.PostAsJsonAsync($"/api/work-orders/{workOrder.Id}/production-records", new ProductionRecordRequest(
            5m, 0m, DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now, location.Id, false))).EnsureSuccessStatusCode();
        progress = await ProgressAsync(admin);
        Assert.Equal(OnboardingStepStatus.Incomplete, progress.Steps.Single(x => x.Key == "first-completion").Status);
        Assert.Equal([workOrder.WorkOrderNo], Codes(progress, "first-completion", OnboardingCatalog.WorkOrdersAwaitingApproval));

        (await admin.PostAsync($"/api/work-orders/{workOrder.Id}/approve", null)).EnsureSuccessStatusCode();
        progress = await ProgressAsync(admin);
        Assert.All(progress.Steps.Where(x => !Definition(x).IsGuidance), x => Assert.Equal(OnboardingStepStatus.Completed, x.Status));

        // 後から在庫を足すと、積まれていた完成品を現物と合わせる手順が出る。棚卸を確定すると完了になる
        (await SelectAsync(admin, "base", "materials")).EnsureSuccessStatusCode();
        Assert.Equal(OnboardingStepStatus.Incomplete, (await ProgressAsync(admin)).Steps.Single(x => x.Key == "reconcile-stock").Status);
        var stocktake = (await (await admin.PostAsJsonAsync("/api/stocktakes", new StocktakeCreateRequest(null)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<StocktakeResponse>())!;
        (await admin.PutAsJsonAsync($"/api/stocktakes/{stocktake.Id}/counts",
            new StocktakeCountRequest([.. stocktake.Lines.Select(l => new StocktakeCountLine(l.Id, l.TheoreticalQuantity))]))).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/stocktakes/{stocktake.Id}/finalize", null)).EnsureSuccessStatusCode();
        // 選んだままの機能の日時は変わらないので、ほかの機能を足しても棚卸のやり直しにならない
        (await SelectAsync(admin, "base", "materials", "shipping")).EnsureSuccessStatusCode();
        Assert.Equal(OnboardingStepStatus.Completed, (await ProgressAsync(admin)).Steps.Single(x => x.Key == "reconcile-stock").Status);
    }

    // ---- 使い方（ONB-04）----

    [Fact]
    public async Task 使い方は工順と部材と検査基準の今の名前を返し_選んでいない機能の値は返さない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);

        // 品目が無ければ、品目の登録を案内する
        var usage = await UsageAsync(admin);
        Assert.Null(usage.Product);
        Assert.Equal(["base"], usage.Features);
        Assert.Equal(["products"], usage.Gaps.Select(x => x.StepKey));

        var cut = await MasterTests.CreateProcessAsync(admin, "PR-01", "切断");
        var pack = await MasterTests.CreateProcessAsync(admin, "PR-02", "梱包");
        await MasterTests.CreateProductAsync(admin, "FG-00", "工順なし", ProductType.Product);
        var product = await MasterTests.CreateProductAsync(admin, "FG-01", "完成品", ProductType.Product);
        var material = await MasterTests.CreateProductAsync(admin, "RM-01", "鋼材", ProductType.Material);
        async Task SaveRoutingAsync(params (int Sequence, int ProcessId)[] steps) =>
            (await admin.PutAsJsonAsync($"/api/products/{product.Id}/routing", steps
                .Select(x => new RoutingStepRequest(x.Sequence, x.ProcessId, 0m, 0m, null, null, null, null, null)).ToList()))
            .EnsureSuccessStatusCode();
        await SaveRoutingAsync((10, cut.Id), (20, pack.Id));
        (await admin.PutAsJsonAsync($"/api/products/{product.Id}/bom", new List<BomItemRequest>
        {
            new(material.Id, 2m, MakeOrBuy.Outsourced, null),
        })).EnsureSuccessStatusCode();
        foreach (var item in new[]
                 {
                     new InspectionItemRequest("INS-01", "寸法", product.Id, null, InspectionType.FinalProduct, null, null, null, null, null),
                     new InspectionItemRequest("INS-02", "切断面", null, cut.Id, InspectionType.InProcess, null, null, null, null, null),
                     new InspectionItemRequest("INS-03", "材質", material.Id, null, InspectionType.Receiving, null, null, null, null, null),
                 })
        {
            (await admin.PostAsJsonAsync("/api/inspection-items", item)).EnsureSuccessStatusCode();
        }

        // 品目を省くと、工順のある品目を優先する。base だけなら部材と検査は返さない
        (await SelectAsync(admin, "base")).EnsureSuccessStatusCode();
        usage = await UsageAsync(admin);
        Assert.Equal("FG-01", usage.Product!.Code);
        Assert.Equal(["切断", "梱包"], usage.Processes.Select(x => x.Name));
        Assert.Empty(usage.Materials);
        Assert.Empty(usage.FinalInspectionItems);
        Assert.All(usage.Processes, x => Assert.Empty(x.InspectionItems));
        Assert.False(usage.AutoApprovesWorkOrders);
        Assert.Equal(["locations"], usage.Gaps.Select(x => x.StepKey));

        (await SelectAsync(admin, "base", "materials", "inspection")).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/locations", new LocationRequest("LOC-P", LocationAreaType.ProductWarehouse, null))).EnsureSuccessStatusCode();
        usage = await UsageAsync(admin, product.Id);
        Assert.Empty(usage.Gaps);
        var line = Assert.Single(usage.Materials);
        // 消費工程が未指定の部材は、工程展開と同じく最終工程で消費する
        Assert.Equal(("RM-01", 2m, 20), (line.Code, line.QuantityPer, line.ConsumedAtSequence));
        Assert.Equal(["材質"], line.ReceivingInspectionItems);
        Assert.Equal(["切断面"], usage.Processes[0].InspectionItems);
        Assert.Empty(usage.Processes[1].InspectionItems);
        Assert.Equal(["寸法"], usage.FinalInspectionItems);

        // 工程の名前と順序を変えると、使い方も変わる
        await SaveRoutingAsync((10, pack.Id), (20, cut.Id));
        (await admin.PutAsJsonAsync($"/api/processes/{cut.Id}", new ProcessRequest("PR-01", "レーザー切断", MakeOrBuy.InHouse))).EnsureSuccessStatusCode();
        Assert.Equal(["梱包", "レーザー切断"], (await UsageAsync(admin, product.Id)).Processes.Select(x => x.Name));
    }

    [Fact]
    public async Task 使い方は足りないものを挙げ_全ロールで読める()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        (await SelectAsync(admin, "base", "materials", "inspection")).EnsureSuccessStatusCode();
        var product = await MasterTests.CreateProductAsync(admin, "FG-01", "完成品", ProductType.Product);
        var material = await MasterTests.CreateProductAsync(admin, "RM-01", "鋼材", ProductType.Material);

        var usage = await UsageAsync(admin, product.Id);
        Assert.Empty(usage.Processes);
        Assert.Equal(["routing", "bom", "locations", "inspection-items"], usage.Gaps.Select(x => x.StepKey));
        // 画面は手順の定義から登録画面へのリンクを作る
        Assert.All(usage.Gaps, x => Assert.NotNull(OnboardingCatalog.Steps.Single(d => d.Key == x.StepKey).MasterTab));

        // ほかの品目の消費工程のずれは挙げない
        var process = await MasterTests.CreateProcessAsync(admin, "PR-01", "組立");
        var other = await MasterTests.CreateProductAsync(admin, "FG-02", "別の品目", ProductType.Product);
        foreach (var id in new[] { product.Id, other.Id })
        {
            (await admin.PutAsJsonAsync($"/api/products/{id}/routing", new List<RoutingStepRequest>
            {
                new(10, process.Id, 0m, 0m, null, null, null, null, null),
            })).EnsureSuccessStatusCode();
            (await admin.PutAsJsonAsync($"/api/products/{id}/bom", new List<BomItemRequest>
            {
                new(material.Id, 1m, MakeOrBuy.Outsourced, null, RoutingSequence: id == other.Id ? 99 : 10),
            })).EnsureSuccessStatusCode();
        }
        Assert.DoesNotContain((await UsageAsync(admin, product.Id)).Gaps, x => x.StepKey == "bom");
        Assert.Equal(["RM-01"], (await UsageAsync(admin, other.Id)).Gaps.Single(x => x.StepKey == "bom").Check!.Items.Select(x => x.Code));

        // 部材と、存在しない品目には使い方が無い
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/onboarding/usage?productId={material.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/onboarding/usage?productId=99999")).StatusCode);

        foreach (var role in MesRoles.All)
        {
            using var client = await TestAuth.CreateUserClientAsync(factory, admin, $"u-{role}", "Passw0rd123", role);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/onboarding/usage")).StatusCode);
        }
    }

    [Fact]
    public void 導入ナビの定義の全文言に英訳がある()
    {
        var original = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        try
        {
            Assert.All(OnboardingCatalog.AllTexts(), text => Assert.DoesNotMatch(
                @"[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}]", OnboardingCatalog.Text(text)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void 導入ナビの定義が指す画面とタブと章は実在する()
    {
        var routes = typeof(MesApp.Client.Web.Layout.NavMenu).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>())
            .Select(r => r.Template.TrimStart('/')).ToHashSet();
        var paths = OnboardingCatalog.AlwaysMenus
            .Concat(OnboardingCatalog.Features.SelectMany(f => f.Menus))
            .Concat(OnboardingCatalog.Steps.Where(x => x.Path is not null).Select(x => x.Path!));
        Assert.All(paths, path => Assert.Contains(path, routes));

        var root = RepositoryRoot();
        var tabs = Regex.Matches(File.ReadAllText(Path.Combine(root, "src/MesApp.Client.Web/Pages/MastersPage.razor")), "case \"([^\"]+)\":")
            .Select(m => m.Groups[1].Value).ToHashSet();
        // どのタブもいずれかの機能に属する（タブを足したときの登録漏れを防ぐ）
        Assert.Equal(tabs.Order(), OnboardingCatalog.Features.SelectMany(f => f.MasterTabs).Distinct().Order());
        Assert.All(OnboardingCatalog.Steps, x =>
        {
            Assert.Equal(x.Path == "masters", x.MasterTab is not null);
            Assert.True(x.MasterTab is null || tabs.Contains(x.MasterTab), x.Key);
            // 手順の行き先は、その機能だけを選んでもメニューとタブに残る（隠した画面へ案内しない）
            Assert.All(x.Features, key =>
            {
                var feature = OnboardingCatalog.Features.Single(f => f.Key == key);
                Assert.True(x.Path is null || OnboardingCatalog.AlwaysMenus.Contains(x.Path) || feature.Menus.Contains(x.Path), $"{x.Key}/{key}");
                Assert.True(x.MasterTab is null || feature.MasterTabs.Contains(x.MasterTab), $"{x.Key}/{key}");
            });

        });
        // どのメニューも章の対応を持つ（章が無い画面は null と書く。書き忘れと区別するため）
        Assert.Equal(OnboardingCatalog.Features.SelectMany(f => f.Menus).Distinct().Order(), OnboardingCatalog.MenuGuides.Keys.Order());
        // 章は日英の両方にあること
        Assert.All(OnboardingCatalog.Steps.Select(x => x.Guide).Concat(OnboardingCatalog.MenuGuides.Values.OfType<string>()), chapter =>
        {
            var guide = chapter.Split('#');
            foreach (var directory in new[] { "docs", "docs/en" })
            {
                var file = Path.Combine(root, directory, Path.ChangeExtension(guide[0], ".md"));
                Assert.True(File.Exists(file), file);
                Assert.True(guide.Length == 1 || File.ReadAllText(file).Contains($"{{#{guide[1]}}}", StringComparison.Ordinal), $"{file}#{guide.Last()}");
            }
        });
        Assert.All(OnboardingCatalog.Presets.SelectMany(p => p.Features), f => Assert.True(OnboardingCatalog.IsFeature(f), f));
    }

    // ---- 公開ガイドへの書き出し（Spec.md 3.8。docs-dev/OnboardingTasks.md ONB-05） ----

    /// <summary>公開ガイドの定義（docs/_data/onboarding.json）を書き直すときに立てる環境変数</summary>
    private const string UpdateGuideVariable = "MESAPP_UPDATE_ONBOARDING_GUIDE";

    private static readonly JsonSerializerOptions GuideJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>公開ガイドが使う形にした定義。並びは定義のまま（アプリのチェックリストと同じ順になる）</summary>
    private static string GuideDefinition()
    {
        using var services = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
        var ui = services.GetRequiredService<IStringLocalizer<UiText>>();

        // 日本語と英語を並べる。画面と同じ引き方で訳すため、表示言語を切り替えて2回引く
        static object Both(Func<string> text)
        {
            var original = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = new CultureInfo("ja");
                var ja = text();
                CultureInfo.CurrentUICulture = new CultureInfo("en");
                return new { ja, en = text() };
            }
            finally
            {
                CultureInfo.CurrentUICulture = original;
            }
        }

        return JsonSerializer.Serialize(new
        {
            Features = OnboardingCatalog.Features.Select(f => new { f.Key, Title = Both(() => OnboardingCatalog.Text(f.Title)) }),
            Presets = OnboardingCatalog.Presets.Select(p => new { p.Key, Title = Both(() => OnboardingCatalog.Text(p.Title)), p.Features }),
            Steps = OnboardingCatalog.Steps.Select(x => new
            {
                x.Key,
                Phase = JsonNamingPolicy.CamelCase.ConvertName(x.Phase.ToString()),
                Title = Both(() => OnboardingCatalog.Text(x.Title)),
                Description = Both(() => OnboardingCatalog.Text(x.Description)),
                x.Features,
                x.Guide,
                x.OnlyWhenAddedLater,
            }),
            // 1つのメニューが複数の機能に属するので、メニューごとに1行にまとめる
            Menus = OnboardingCatalog.Features.SelectMany(f => f.Menus).Distinct().Select(path => new
            {
                Path = path,
                Title = Both(() => NavMenuLabels.Of(path, ui)),
                Features = OnboardingCatalog.Features.Where(f => f.Menus.Contains(path)).Select(f => f.Key),
                Guide = OnboardingCatalog.MenuGuides[path],
            }),
        }, GuideJson).ReplaceLineEndings("\n") + "\n";
    }

    [Fact]
    public void 公開ガイドの導入ナビの定義がアプリの定義と同じ()
    {
        var path = Path.Combine(RepositoryRoot(), "docs/_data/onboarding.json");
        var current = GuideDefinition();
        if (Environment.GetEnvironmentVariable(UpdateGuideVariable) == "1")
        {
            File.WriteAllText(path, current);
        }
        var saved = File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
        Assert.True(saved == current,
            $"公開ガイドの docs/_data/onboarding.json が、導入ナビの定義（OnboardingCatalog と訳・メニュー名）と違います。" +
            $"$env:{UpdateGuideVariable}='1' を立ててこのテストを流すと書き直されます。書き直したファイルは同じコミットに入れてください。");
    }

    private static Task<HttpResponseMessage> SelectAsync(HttpClient client, params string[] features) =>
        client.PutAsJsonAsync("/api/onboarding/selection", new SaveOnboardingSelectionRequest([.. features]));

    private static async Task<OnboardingProgressResponse> ProgressAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<OnboardingProgressResponse>("/api/onboarding/progress"))!;

    private static async Task<OnboardingUsageResponse> UsageAsync(HttpClient client, int? productId = null) =>
        (await client.GetFromJsonAsync<OnboardingUsageResponse>($"/api/onboarding/usage{(productId is null ? null : $"?productId={productId}")}"))!;

    private static OnboardingStep Definition(OnboardingStepProgress step) =>
        OnboardingCatalog.Steps.Single(x => x.Key == step.Key);

    /// <summary>手順の「確認」。該当が無ければ null</summary>
    private static OnboardingCheckResult? Check(OnboardingProgressResponse progress, string step, OnboardingCheck check) =>
        progress.Steps.Single(x => x.Key == step).Checks.SingleOrDefault(c => c.Key == check.Key);

    private static IEnumerable<string> Codes(OnboardingProgressResponse progress, string step, OnboardingCheck check) =>
        Check(progress, step, check)?.Items.Select(x => x.Code) ?? [];

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ParallelFactoryMES.slnx")))
            {
                return directory.FullName;
            }
        }
        throw new DirectoryNotFoundException("リポジトリのルートが見つかりません。");
    }
}
