using System.Net;
using System.Net.Http.Json;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Common;
using MesApp.Core.Contracts.Masters;
using MesApp.Core.Contracts.Production;
using MesApp.Core.Contracts.Quality;
using MesApp.Core.Contracts.Users;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MesApp.Api.Tests;

public class QualityTests
{
    // ---- Webhook の発行（Spec.md 3.8 Webhook。docs-dev/WebhookTasks.md WHK-03） ----

    [Fact]
    public async Task ロットの状態の変化と不適合の起票がWebhookの送信待ちに積まれる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 10m, ctx.MaterialLocationId, lotNumber: "RM-A");
        // 購読していない種類（ここでは作業指示）は積まない
        await TestAuth.SubscribeWebhooksAsync(admin, WebhookEventTypes.LotStatusChanged, WebhookEventTypes.NonconformanceCreated);

        (await admin.PostAsJsonAsync("/api/inventory/status",
            new MesApp.Core.Contracts.Inventory.LotStatusRequest(lot.Id, LotStockStatus.OnHold, "品質確認中"))).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/nonconformances", new NonconformanceCreateRequest(
            NonconformanceSource.Receiving, lot.Id, null, null, "外観不良", null, null))).EnsureSuccessStatusCode();

        var queued = await TestAuth.QueuedWebhooksAsync(factory);
        Assert.Equal([WebhookEventTypes.LotStatusChanged, WebhookEventTypes.NonconformanceCreated], queued.Select(q => q.Type));
        var held = queued[0].Data;
        Assert.Equal("RM-A", held.GetProperty("lotNumber").GetString());
        Assert.Equal("RM-01", held.GetProperty("productCode").GetString());
        Assert.Equal("Normal", held.GetProperty("fromStatus").GetString());
        Assert.Equal("OnHold", held.GetProperty("toStatus").GetString());
        Assert.Equal("Manual", held.GetProperty("source").GetString());
        Assert.Equal("品質確認中", held.GetProperty("reason").GetString());
        Assert.Contains("「保留」", queued[0].Summary);
        var report = queued[1].Data;
        Assert.StartsWith(NumberingServicePrefix, report.GetProperty("reportNo").GetString());
        Assert.Equal("Receiving", report.GetProperty("source").GetString());
        Assert.Equal("RM-A", report.GetProperty("lotNumber").GetString());
        Assert.Equal("RM-01", report.GetProperty("productCode").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, report.GetProperty("workOrderNo").ValueKind);
    }

    private const string NumberingServicePrefix = MesApp.Api.Services.NumberingService.NonconformanceNoPrefix;

    [Fact]
    public async Task 検査と作業時間とトラブル報告をCSVで取り込める()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        await Phase3TestData.SetupAsync(admin);
        async Task ImportAsync(string path, string csv)
        {
            var result = await Phase3TestData.ImportCsvAsync(admin, path, csv);
            Assert.True(result.Succeeded, $"{path}: " + string.Join(" / ", result.Errors.Select(e => $"{e.Line}行目 {e.Message}")));
        }
        await ImportAsync("masters/csv/inspection-items",
            "Code,Name,TargetProductCode,Type,LowerLimit,UpperLimit\nINS-R,受入寸法,RM-01,Receiving,9.5,10.5\nINS-P,工程内外観,FG-01,InProcess,,\n");
        await ImportAsync("masters/csv/inspection-devices",
            "Code,Name,CalibrationDueOn\nDV-OK,ノギス,2099-12-31\nDV-NG,期限切れノギス,2020-01-31\n");
        await ImportAsync("actuals/csv/receiving", "ProductCode,Quantity,LocationCode,LotNumber\nRM-01,100,LOC-M,RM-LOT-1\n");
        await ImportAsync("actuals/csv/manufacturing-orders", "OrderNo,ProductCode,Quantity,Approve,Expand\nORD-1,FG-01,10,true,true\n");

        const string inspectionHeader =
            "InspectionKey,Type,LotNumber,OrderNo,Sequence,ItemCode,SampleNo,MeasuredValue,TextValue,Judgment,DeviceCode,Judge,Grade,Note\n";
        await ImportAsync("actuals/csv/inspections", inspectionHeader
            + "K1,受入検査,RM-LOT-1,,,INS-R,1,10.0,,,DV-OK,true,A,初回受入\n"
            + "K1,,,,,INS-R,2,10.5,,,DV-OK,,,\n"
            + "K2,InProcess,,ORD-1,1,INS-P,1,,外観良好,合格,,false,,\n");
        var orders = (await admin.GetFromJsonAsync<PagedResult<InspectionOrderResponse>>("/api/inspection-orders"))!.Items;
        var receiving = orders.Single(o => o.Type == InspectionOrderType.Receiving);
        Assert.Equal(InspectionOrderStatus.Judged, receiving.Status);
        Assert.Equal(InspectionJudgment.Pass, receiving.OverallJudgment);
        Assert.Equal(2, receiving.Results.Count);
        Assert.Equal("初回受入", receiving.Note);
        var inProcess = orders.Single(o => o.Type == InspectionOrderType.InProcess);
        Assert.Equal("ORD-1-01", inProcess.TargetWorkOrderNo);
        Assert.Equal(InspectionOrderStatus.InProgress, inProcess.Status); // Judge=false は実績の登録まで

        // 校正期限切れの検査機・未登録ロット・作業指示の無い工程内検査・未登録の検査項目は行番号付きで返り、1件も登録されない
        var invalid = await Phase3TestData.ImportCsvAsync(admin, "actuals/csv/inspections", inspectionHeader
            + "E1,Receiving,RM-LOT-1,,,INS-R,1,10,,,DV-NG,true,,\n"
            + "E2,Receiving,NO-LOT,,,INS-R,1,10,,,,,,\n"
            + "E3,InProcess,,,,INS-P,1,,,合格,,,,\n"
            + "E4,Receiving,RM-LOT-1,,,INS-X,1,10,,,,,,\n");
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 2 && e.Message.Contains("校正"));
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("NO-LOT"));
        Assert.Contains(invalid.Errors, e => e.Line == 4 && e.Message.Contains("OrderNo"));
        Assert.Contains(invalid.Errors, e => e.Line == 5 && e.Message.Contains("INS-X"));
        Assert.Equal(2, (await admin.GetFromJsonAsync<PagedResult<InspectionOrderResponse>>("/api/inspection-orders"))!.Total);

        await ImportAsync("actuals/csv/work-time-records",
            "Type,IndirectCategory,OrderNo,Sequence,StartedAt,EndedAt,Note\n"
            + "Direct,,ORD-1,1,2026-09-17 08:00,2026-09-17 09:00,\n"
            + "間接作業,部材準備,,,2026-09-17 09:00,2026-09-17 09:30,\n");
        var workTimes = (await admin.GetFromJsonAsync<List<Core.Contracts.Execution.WorkTimeResponse>>("/api/work-time-records"))!;
        Assert.Equal(2, workTimes.Count);
        Assert.Contains(workTimes, w => w.WorkOrderNo == "ORD-1-01" && w.Type == WorkTimeType.Direct);
        var workTimeError = await Phase3TestData.ImportCsvAsync(admin, "actuals/csv/work-time-records",
            "Type,StartedAt\nDirect,2026-09-17 10:00\n");
        Assert.Contains("直接作業", Assert.Single(workTimeError.Errors).Message);

        // トラブル報告は単票APIと同じく誰でも取り込める（検査は品質管理の権限が要る）
        using var operator_ = await TestAuth.CreateUserClientAsync(
            factory, admin, "operator1", "Passw0rd123", MesRoles.Operator);
        var trouble = await Phase3TestData.ImportActualCsvAsync(operator_, "trouble-reports",
            "OccurredAt,Category,OrderNo,Sequence,EquipmentAssetNo,Content\n2026-09-17 10:15,品質,ORD-1,1,,バリの発生\n");
        Assert.True(trouble.Succeeded);
        var reports = (await admin.GetFromJsonAsync<PagedResult<Core.Contracts.Execution.TroubleReportResponse>>(
            "/api/trouble-reports"))!.Items;
        Assert.Equal("ORD-1-01", Assert.Single(reports).WorkOrderNo);
        var troubleError = await Phase3TestData.ImportActualCsvAsync(operator_, "trouble-reports",
            "OccurredAt,Category,EquipmentAssetNo,Content\n2026-09-17 10:15,Safety,EQ-X,転倒\n");
        Assert.Contains("EQ-X", Assert.Single(troubleError.Errors).Message);
        Assert.Equal(HttpStatusCode.Forbidden, (await Phase3TestData.PostActualCsvAsync(
            operator_, "inspections", inspectionHeader + "K9,Receiving,RM-LOT-1,,,INS-R,1,10,,,,,,\n")).StatusCode);
    }

    /// <summary>完成品FG-01の完成品検査基準（外径9.5〜10.5）を登録する</summary>
    private static async Task<InspectionItemResponse> CreateFinalInspectionItemAsync(
        HttpClient admin, int productId, decimal lower = 9.5m, decimal upper = 10.5m)
    {
        var response = await admin.PostAsJsonAsync("/api/inspection-items",
            new InspectionItemRequest("INS-01", "外径測定", productId, null, InspectionType.FinalProduct,
                lower, upper, 10m, "ノギス", 1));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<InspectionItemResponse>())!;
    }

    [Fact]
    public async Task 工程内検査の基準は対象品目と対象工程の両方が合うものだけが選ばれる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var other = await MasterTests.CreateProductAsync(admin, "FG-99", "別の完成品", ProductType.Product);
        var otherProcess = await MasterTests.CreateProcessAsync(admin, "PR-99", "別工程");
        async Task<int> CreateItemAsync(string code, int? productId, int? processId)
        {
            var response = await admin.PostAsJsonAsync("/api/inspection-items",
                new InspectionItemRequest(code, code, productId, processId, InspectionType.InProcess,
                    null, null, null, null, null));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<InspectionItemResponse>())!.Id;
        }
        await CreateItemAsync("INS-A", ctx.ProductId, ctx.ProcessId);   // この品目のこの工程
        await CreateItemAsync("INS-B", ctx.ProductId, null);            // この品目のどの工程でも
        await CreateItemAsync("INS-C", null, ctx.ProcessId);            // この工程ならどの品目でも
        var otherProductItem = await CreateItemAsync("INS-D", other.Id, ctx.ProcessId);   // 別品目の同じ工程
        await CreateItemAsync("INS-E", ctx.ProductId, otherProcess.Id); // 同じ品目の別工程

        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var workOrderId = order.WorkOrders[0].Id;
        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.InProcess, null, workOrderId, null, null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var inspection = await created.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(["INS-A", "INS-B", "INS-C"], inspection!.Items.Select(i => i.Code).Order());

        // 指定した基準も同じ条件で確かめる（別品目の基準では検査させない）
        var manual = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.InProcess, null, workOrderId, [otherProductItem], null));
        Assert.Equal(HttpStatusCode.BadRequest, manual.StatusCode);
        Assert.Contains("INS-D", await manual.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task 保留ロットや判定前の指示があるロットには発行できず再検査の取消で不良に戻る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);
        async Task<HttpResponseMessage> IssueAsync(InspectionOrderType type) =>
            await admin.PostAsJsonAsync("/api/inspection-orders",
                new InspectionOrderCreateRequest(type, lot.Id, null, null, null));
        async Task<LotStockStatus> LotStatusAsync() =>
            (await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>($"/api/inventory/lots/{lot.Id}"))!.StockStatus;

        // 保留中のロットには発行できない（発行→取消で保留が外れてしまう）
        (await admin.PostAsJsonAsync("/api/inventory/status",
            new Core.Contracts.Inventory.LotStatusRequest(lot.Id, LotStockStatus.OnHold, "調査中"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await IssueAsync(InspectionOrderType.FinalProduct)).StatusCode);
        Assert.Equal(LotStockStatus.OnHold, await LotStatusAsync());
        (await admin.PostAsJsonAsync("/api/inventory/status",
            new Core.Contracts.Inventory.LotStatusRequest(lot.Id, LotStockStatus.Normal, "調査完了"))).EnsureSuccessStatusCode();

        // 判定前の指示があるロットには重ねて発行できない（先に合格した方でロットが正常になってしまう）
        var first = await (await IssueAsync(InspectionOrderType.FinalProduct)).Content.ReadFromJsonAsync<InspectionOrderResponse>();
        var duplicated = await IssueAsync(InspectionOrderType.FinalProduct);
        Assert.Equal(HttpStatusCode.Conflict, duplicated.StatusCode);
        Assert.Contains(first!.OrderNo, await duplicated.Content.ReadAsStringAsync());
        // サンプル検査はロットを拘束しないので重ねてよい
        (await admin.PostAsJsonAsync("/api/inspection-items",
            new InspectionItemRequest("INS-S", "保管サンプル外観", ctx.ProductId, null, InspectionType.Sample,
                null, null, null, "目視", 1))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Created, (await IssueAsync(InspectionOrderType.Sample)).StatusCode);

        // 不合格で不良になったロットは再検査だけ発行でき、再検査を取り消すと不良に戻る（正常にしない）
        await admin.PostAsJsonAsync($"/api/inspection-orders/{first.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 12.0m, null, null) });
        (await admin.PostAsJsonAsync($"/api/inspection-orders/{first.Id}/judge", new InspectionJudgeRequest(null)))
            .EnsureSuccessStatusCode();
        Assert.Equal(LotStockStatus.Defective, await LotStatusAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await IssueAsync(InspectionOrderType.FinalProduct)).StatusCode);
        var reinspection = await (await IssueAsync(InspectionOrderType.Reinspection)).Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(LotStockStatus.AwaitingInspection, await LotStatusAsync());
        (await admin.PostAsync($"/api/inspection-orders/{reinspection!.Id}/cancel", null)).EnsureSuccessStatusCode();
        Assert.Equal(LotStockStatus.Defective, await LotStatusAsync());
    }

    [Fact]
    public async Task 規格値で決まる合否は手で変えられずサンプリング数がそろうまで判定できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var response = await admin.PostAsJsonAsync("/api/inspection-items",
            new InspectionItemRequest("INS-01", "外径測定", ctx.ProductId, null, InspectionType.FinalProduct,
                9.5m, 10.5m, 10m, "ノギス", 2));
        var item = (await response.Content.ReadFromJsonAsync<InspectionItemResponse>())!;
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);
        var order = (await (await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null)))
            .Content.ReadFromJsonAsync<InspectionOrderResponse>())!;

        // 規格外の測定値を「合格」と指定しても通さない（規格外品を使うなら不適合の特採で処置する）
        var overridden = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 12.0m, null, InspectionJudgment.Pass) });
        Assert.Equal(HttpStatusCode.BadRequest, overridden.StatusCode);
        // 自動判定と同じ合否なら指定してもよい
        var recorded = await (await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, InspectionJudgment.Pass) }))
            .Content.ReadFromJsonAsync<InspectionOrderResponse>();

        // サンプリング数2に対して1サンプルでは判定できない
        var early = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/judge", new InspectionJudgeRequest(null));
        Assert.Equal(HttpStatusCode.BadRequest, early.StatusCode);
        Assert.Contains("サンプリング数", await early.Content.ReadAsStringAsync());

        // 訂正も同じ条件：規格外の値へ直しながら合格にはできない
        var resultId = recorded!.Results.Single().Id;
        var badCorrection = await admin.PutAsJsonAsync($"/api/inspection-orders/{order.Id}/results/{resultId}",
            new InspectionResultCorrectionRequest(11.0m, null, InspectionJudgment.Pass, "転記ミス"));
        Assert.Equal(HttpStatusCode.BadRequest, badCorrection.StatusCode);

        (await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 2, 10.1m, null, null) })).EnsureSuccessStatusCode();
        var judged = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/judge", new InspectionJudgeRequest(null));
        Assert.Equal(HttpStatusCode.OK, judged.StatusCode);
    }

    [Fact]
    public async Task 再検査は直近の判定済みの検査の基準を引き継ぎ取消済みの検査は訂正できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var receivingItem = (await (await admin.PostAsJsonAsync("/api/inspection-items",
            new InspectionItemRequest("INS-R", "受入寸法", ctx.MaterialId, null, InspectionType.Receiving,
                9.5m, 10.5m, 10m, "ノギス", 1))).Content.ReadFromJsonAsync<InspectionItemResponse>())!;
        async Task<HttpResponseMessage> IssueAsync(InspectionOrderType type, int lotId) =>
            await admin.PostAsJsonAsync("/api/inspection-orders", new InspectionOrderCreateRequest(type, lotId, null, null, null));

        // 判定済みの検査が無いロットは再検査できない
        var fresh = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 10m, ctx.MaterialLocationId);
        Assert.Equal(HttpStatusCode.BadRequest, (await IssueAsync(InspectionOrderType.Reinspection, fresh.Id)).StatusCode);

        // 受入検査で不合格になった部材ロットの再検査は、受入の基準を引き継ぐ（完成品の基準を探さない）
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 100m, ctx.MaterialLocationId);
        var first = (await (await IssueAsync(InspectionOrderType.Receiving, lot.Id)).Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        await admin.PostAsJsonAsync($"/api/inspection-orders/{first.Id}/results",
            new List<InspectionResultRequest> { new(receivingItem.Id, 1, 12.0m, null, null) });
        (await admin.PostAsJsonAsync($"/api/inspection-orders/{first.Id}/judge", new InspectionJudgeRequest(null)))
            .EnsureSuccessStatusCode();
        var reinspection = await IssueAsync(InspectionOrderType.Reinspection, lot.Id);
        Assert.Equal(HttpStatusCode.Created, reinspection.StatusCode);
        var reinspectionOrder = (await reinspection.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        Assert.Equal(["INS-R"], reinspectionOrder.Items.Select(i => i.Code));

        // 取り消した検査の実績は訂正できない
        var recorded = (await (await admin.PostAsJsonAsync($"/api/inspection-orders/{reinspectionOrder.Id}/results",
            new List<InspectionResultRequest> { new(receivingItem.Id, 1, 10.0m, null, null) }))
            .Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        (await admin.PostAsync($"/api/inspection-orders/{reinspectionOrder.Id}/cancel", null)).EnsureSuccessStatusCode();
        var correction = await admin.PutAsJsonAsync(
            $"/api/inspection-orders/{reinspectionOrder.Id}/results/{recorded.Results.Single().Id}",
            new InspectionResultCorrectionRequest(10.1m, null, InspectionJudgment.Pass, "転記ミス"));
        Assert.Equal(HttpStatusCode.Conflict, correction.StatusCode);
    }

    [Fact]
    public async Task 検査指示を取消すと検査待ちのロットが解放され承認済みは取消せない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        var order = await created.Content.ReadFromJsonAsync<InspectionOrderResponse>();

        // 取消すと指示は取消状態になり、検査待ちで拘束していたロットは正常へ戻る
        var canceled = await admin.PostAsync($"/api/inspection-orders/{order!.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, canceled.StatusCode);
        var afterCancel = await canceled.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(InspectionOrderStatus.Canceled, afterCancel!.Status);
        var lotAfterCancel = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.Normal, lotAfterCancel!.StockStatus);

        // 取消済みは再度取消せない
        Assert.Equal(HttpStatusCode.Conflict,
            (await admin.PostAsync($"/api/inspection-orders/{order.Id}/cancel", null)).StatusCode);

        // 承認済みも取消せない
        var second = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        var order2 = await second.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        await admin.PostAsJsonAsync($"/api/inspection-orders/{order2!.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null) });
        await admin.PostAsJsonAsync($"/api/inspection-orders/{order2.Id}/judge", new InspectionJudgeRequest(null));
        (await admin.PostAsync($"/api/inspection-orders/{order2.Id}/approve", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict,
            (await admin.PostAsync($"/api/inspection-orders/{order2.Id}/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task 不適合をCSVで起票しロット番号で指して承認まで進められる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var lotA = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 10m, ctx.MaterialLocationId, lotNumber: "RM-A");
        await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 10m, ctx.MaterialLocationId, lotNumber: "RM-B");
        // 番号の分からない不適合（自動起票と同じく自動採番）
        (await admin.PostAsJsonAsync("/api/nonconformances", new NonconformanceCreateRequest(
            NonconformanceSource.Receiving, lotA.Id, null, null, "外観不良", null, null))).EnsureSuccessStatusCode();

        // 作業者は起票できるが、対応指示は品質管理だけ。1行でも誤りがあれば起票も取り消す
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        var denied = await Phase3TestData.ImportActualCsvAsync(operator_, "nonconformances", """
            ReportNo,LotNumber,Content,Action
            CSV-NC-1,RM-B,寸法不良,
            ,RM-A,,Hold
            """);
        Assert.False(denied.Succeeded);
        Assert.Contains(denied.Errors, e => e.Line == 3 && e.Message.Contains("品質管理"));
        Assert.Single((await admin.GetFromJsonAsync<PagedResult<NonconformanceResponse>>("/api/nonconformances"))!.Items);

        // 番号の分からない不適合をロット番号で指し、対応指示→対応記録→承認まで1行で進める（保留でロットは保留になる）
        var imported = await Phase3TestData.ImportActualCsvAsync(admin, "nonconformances", """
            ReportNo,LotNumber,Source,Content,Action,ActionInstruction,ActionRecord,Approve
            ,RM-A,,,保留,再検査まで保留,再検査で合格,true
            CSV-NC-1,RM-B,受入,寸法不良,,,,
            CSV-NC-2,RM-B,受入,外観不良,,,,
            """);
        Assert.True(imported.Succeeded, string.Join(" / ", imported.Errors.Select(e => $"{e.Line} {e.Message}")));
        var reports = (await admin.GetFromJsonAsync<PagedResult<NonconformanceResponse>>("/api/nonconformances"))!.Items;
        var closed = reports.Single(r => r.LotNumber == "RM-A");
        Assert.Equal(NonconformanceStatus.Closed, closed.Status);
        Assert.Equal(NonconformanceAction.Hold, closed.Action);
        Assert.Equal("再検査で合格", closed.ActionRecord);
        Assert.Contains(reports, r => r.ReportNo == "CSV-NC-1" && r.Status == NonconformanceStatus.Open);

        // 同じロットに未完了の不適合が2件あると、ロット番号ではどれか決まらない。自動採番の形式（NC〜）の番号も拒否する
        var ambiguous = await Phase3TestData.ImportActualCsvAsync(admin, "nonconformances", """
            ReportNo,LotNumber,Content,Action
            ,RM-B,,Hold
            NC-9,RM-B,外観不良,
            """);
        Assert.False(ambiguous.Succeeded);
        Assert.Contains(ambiguous.Errors, e => e.Line == 2 && e.Message.Contains("2 件"));
        Assert.Contains(ambiguous.Errors, e => e.Line == 3 && e.Message.Contains("自動採番"));

        // 番号で指せば、既存の不適合を進められる
        var byNumber = await Phase3TestData.ImportActualCsvAsync(admin, "nonconformances", """
            ReportNo,Action,ActionInstruction
            CSV-NC-2,Discard,廃棄する
            """);
        Assert.True(byNumber.Succeeded, string.Join(" / ", byNumber.Errors.Select(e => e.Message)));
        var lotB = (await admin.GetFromJsonAsync<PagedResult<MesApp.Core.Contracts.Inventory.StockResponse>>("/api/inventory/stocks?pageSize=100"))!
            .Items.Single(s => s.LotNumber == "RM-B");
        Assert.Equal(LotStockStatus.ToBeDiscarded, lotB.LotStatus);
    }

    [Fact]
    public async Task サンプル品をCSVで採取すると在庫から抜かれ保管を終えられる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 10m, ctx.ProductLocationId, lotNumber: "FG-A");

        // 在庫を超える採取があれば、正しい行も取り消す
        var invalid = await Phase3TestData.ImportActualCsvAsync(admin, "sample-storages", """
            SampleNo,LotNumber,Quantity,StorageLocationCode,RetainUntil,Close
            CSV-SP-1,FG-A,1,LOC-M,2027-09-30,
            CSV-SP-2,FG-A,99,LOC-M,,
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 3);
        Assert.Equal(10m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));

        var imported = await Phase3TestData.ImportActualCsvAsync(admin, "sample-storages", """
            SampleNo,LotNumber,Quantity,StorageLocationCode,RetainUntil,Close
            CSV-SP-1,FG-A,1,LOC-M,2027-09-30,
            CSV-SP-2,FG-A,2,LOC-M,,払出
            """);
        Assert.True(imported.Succeeded, string.Join(" / ", imported.Errors.Select(e => e.Message)));
        Assert.Equal(7m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));
        var samples = (await admin.GetFromJsonAsync<List<MesApp.Core.Contracts.Inventory.SampleStorageResponse>>("/api/sample-storages"))!;
        Assert.Equal(SampleStorageStatus.Stored, samples.Single(s => s.SampleNo == "CSV-SP-1").Status);
        Assert.Equal(SampleStorageStatus.Consumed, samples.Single(s => s.SampleNo == "CSV-SP-2").Status);

        // 登録済みの番号は保管の終了だけ。在庫は動かさない
        var closed = await Phase3TestData.ImportActualCsvAsync(admin, "sample-storages", """
            SampleNo,Close
            CSV-SP-1,Disposed
            """);
        Assert.True(closed.Succeeded, string.Join(" / ", closed.Errors.Select(e => e.Message)));
        Assert.Equal(7m, await Phase3TestData.GetStockQuantityAsync(admin, lot.Id));

        // 品質管理の権限（作業者は取り込めない）
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await Phase3TestData.PostActualCsvAsync(operator_, "sample-storages",
            "SampleNo,Close\nCSV-SP-1,Disposed\n")).StatusCode);
    }

    [Fact]
    public async Task 校正をCSVで記録すると検査機の次回期限が更新される()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var created = await admin.PostAsJsonAsync("/api/inspection-devices",
            new InspectionDeviceRequest("MD-OLD", "期限切れノギス", null, null,
                new DateOnly(2025, 1, 10), new DateOnly(2026, 1, 10), 365, null));
        created.EnsureSuccessStatusCode();
        var device = (await created.Content.ReadFromJsonAsync<InspectionDeviceResponse>())!;

        // 未登録の検査機の行があれば、正しい行も記録しない
        var invalid = await Phase3TestData.ImportActualCsvAsync(admin, "calibrations", """
            DeviceCode,CalibratedOn,NextDueOn,Result
            MD-OLD,2026-09-02,,合格
            MD-X,2026-09-02,,合格
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("MD-X"));
        Assert.Equal(new DateOnly(2026, 1, 10),
            (await admin.GetFromJsonAsync<InspectionDeviceResponse>($"/api/inspection-devices/{device.Id}"))!.CalibrationDueOn);

        // 次回期限を省略すると校正周期から決まる（単票の校正記録と同じ）。履歴も1件残る
        var imported = await Phase3TestData.ImportActualCsvAsync(admin, "calibrations", """
            DeviceCode,CalibratedOn,NextDueOn,Result
            MD-OLD,2026-09-02,,合格
            """);
        Assert.True(imported.Succeeded, string.Join(" / ", imported.Errors.Select(e => e.Message)));
        var updated = (await admin.GetFromJsonAsync<InspectionDeviceResponse>($"/api/inspection-devices/{device.Id}"))!;
        Assert.Equal(new DateOnly(2026, 9, 2), updated.CalibratedOn);
        Assert.Equal(new DateOnly(2027, 9, 2), updated.CalibrationDueOn);
        var history = (await admin.GetFromJsonAsync<List<InspectionDeviceCalibrationResponse>>(
            $"/api/inspection-devices/{device.Id}/calibrations"))!;
        Assert.Equal("合格", Assert.Single(history).Result);

        // 校正の記録は品質管理の権限（作業者は取り込めない）
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await Phase3TestData.PostActualCsvAsync(operator_, "calibrations",
            "DeviceCode,CalibratedOn\nMD-OLD,2026-09-03\n")).StatusCode);
    }

    [Fact]
    public async Task 校正期限切れの検査機では検査実績を登録できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var expired = await admin.PostAsJsonAsync("/api/inspection-devices",
            new InspectionDeviceRequest("MD-OLD", "期限切れノギス", null, null,
                new DateOnly(2025, 1, 10), new DateOnly(2026, 1, 10), 365, null));
        expired.EnsureSuccessStatusCode();
        var expiredDevice = (await expired.Content.ReadFromJsonAsync<InspectionDeviceResponse>())!;

        var valid = await admin.PostAsJsonAsync("/api/inspection-devices",
            new InspectionDeviceRequest("MD-OK", "校正済みノギス", null, null,
                DateOnly.FromDateTime(DateTime.Today), DateOnly.FromDateTime(DateTime.Today).AddYears(1),
                365, null));
        valid.EnsureSuccessStatusCode();
        var validDevice = (await valid.Content.ReadFromJsonAsync<InspectionDeviceResponse>())!;

        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        created.EnsureSuccessStatusCode();
        var order = (await created.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;

        // 校正期限を過ぎた機器で測った結果は品質保証の根拠にならないため拒否する（C-20-50-03）
        var rejected = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null, expiredDevice.Id) });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

        // 存在しない検査機は400
        var missing = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null, 9999) });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // 校正済みの機器なら登録でき、どの機器で測ったかが実績に残る（成績書に出す）
        var accepted = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null, validDevice.Id) });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var body = (await accepted.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        Assert.Equal("MD-OK", body.Results[0].InspectionDeviceCode);

        // 検査機を指定しない従来どおりの登録も引き続きできる
        var withoutDevice = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 2, 10.0m, null, null) });
        Assert.Equal(HttpStatusCode.OK, withoutDevice.StatusCode);
    }

    [Fact]
    public async Task 検査指示から実績登録判定承認まで通しで動作しロットステータスへ反映される()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        // 検査指示発行（項目は品目の完成品基準を自動選択）→ ロットは検査待ちへ
        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var order = await created.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.StartsWith("IN", order!.OrderNo);
        Assert.Single(order.Items);
        var lotAfterCreate = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.AwaitingInspection, lotAfterCreate!.StockStatus);

        // 実績未登録では判定できない
        var premature = await admin.PostAsJsonAsync(
            $"/api/inspection-orders/{order.Id}/judge", new InspectionJudgeRequest(null));
        Assert.Equal(HttpStatusCode.BadRequest, premature.StatusCode);

        // 実績登録（規格内 → 自動で合格判定）
        var results = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null) });
        Assert.Equal(HttpStatusCode.OK, results.StatusCode);
        var withResults = await results.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(InspectionJudgment.Pass, withResults!.Results[0].Judgment);

        // 総合判定（合格）→ ロットは正常へ、グレードも設定（C-60-10-01）
        var judged = await admin.PostAsJsonAsync(
            $"/api/inspection-orders/{order.Id}/judge", new InspectionJudgeRequest("A"));
        Assert.Equal(HttpStatusCode.OK, judged.StatusCode);
        var judgedBody = await judged.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(InspectionJudgment.Pass, judgedBody!.OverallJudgment);
        var lotAfterJudge = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.Normal, lotAfterJudge!.StockStatus);
        Assert.Equal("A", lotAfterJudge.Grade);

        // 承認（C-20-10-06）
        var approved = await admin.PostAsync($"/api/inspection-orders/{order.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }

    [Fact]
    public async Task 検査項目の必要スキルは発行時に写り検査実績の登録者と照合される()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var skill = (await (await admin.PostAsJsonAsync("/api/skills",
            new SkillRequest("SK-QC", "検査員認定", SkillType.Certification, true)))
            .Content.ReadFromJsonAsync<SkillResponse>())!;
        var created = await admin.PostAsJsonAsync("/api/inspection-items",
            new InspectionItemRequest("INS-01", "外径測定", ctx.ProductId, null, InspectionType.FinalProduct,
                9.5m, 10.5m, 10m, "ノギス", 1, skill.Id));
        var item = (await created.Content.ReadFromJsonAsync<InspectionItemResponse>())!;
        Assert.Equal("検査員認定", item.RequiredSkillName);

        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 10m, ctx.ProductLocationId);
        var order = (await (await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null)))
            .Content.ReadFromJsonAsync<InspectionOrderResponse>())!;

        // 発行後にマスタから必要スキルを外しても、発行済みの検査の照合条件は変わらない（スナップショット）
        (await admin.PutAsJsonAsync($"/api/inspection-items/{item.Id}",
            new InspectionItemRequest("INS-01", "外径測定", ctx.ProductId, null, InspectionType.FinalProduct,
                9.5m, 10.5m, 10m, "ノギス", 1))).EnsureSuccessStatusCode();

        List<InspectionResultRequest> results = [new(item.Id, 1, 10.0m, null, null)];
        var rejected = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results", results);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var problem = await rejected.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        Assert.Contains("検査員認定", problem!.Title);

        // 有効期限内の資格を付与すると登録できる
        var me = (await admin.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users"))!
            .Single(u => u.UserName == TestAuth.AdminUser);
        (await admin.PutAsJsonAsync($"/api/users/{me.Id}/skills",
            new List<UserSkillRequest> { new(skill.Id, null, DateOnly.FromDateTime(DateTime.Today).AddYears(1)) }))
            .EnsureSuccessStatusCode();
        var accepted = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results", results);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task 管理図は検査指示ごとに群を作り取消した検査の測定値を使わない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);

        async Task<InspectionOrderResponse> InspectAsync(params decimal[] values)
        {
            var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 10m, ctx.ProductLocationId);
            var created = await admin.PostAsJsonAsync("/api/inspection-orders",
                new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
            var order = (await created.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
            (await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
                    values.Select((v, i) => new InspectionResultRequest(item.Id, i + 1, v, null, null)).ToList()))
                .EnsureSuccessStatusCode();
            return order;
        }

        await InspectAsync(10.0m, 10.2m);
        await InspectAsync(9.9m, 10.1m);
        var canceled = await InspectAsync(12.0m, 12.4m);
        (await admin.PostAsync($"/api/inspection-orders/{canceled.Id}/cancel", null)).EnsureSuccessStatusCode();

        var chart = await admin.GetFromJsonAsync<ControlChartResponse>(
            $"/api/quality/control-chart?inspectionItemId={item.Id}");

        Assert.Equal(2, chart!.Points.Count);
        Assert.DoesNotContain(chart.Points, p => p.OrderNo == canceled.OrderNo);
        Assert.False(chart.IsIndividuals);
        Assert.Equal(2, chart.SubgroupSize);
        Assert.Equal(10.05m, chart.CenterLine); // (10.1 + 10.0) / 2
        Assert.Equal(9.5m, chart.LowerSpecLimit); // 規格は検査指示のスナップショット
        Assert.Equal(10.5m, chart.UpperSpecLimit);
        Assert.NotNull(chart.Cpk);

        // 期間外を指定すると点は無く、管理限界も出さない
        var empty = await admin.GetFromJsonAsync<ControlChartResponse>(
            $"/api/quality/control-chart?inspectionItemId={item.Id}&from=2020-01-01&to=2020-01-31");
        Assert.Empty(empty!.Points);
        Assert.Null(empty.CenterLine);

        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync("/api/quality/control-chart?inspectionItemId=99999")).StatusCode);
    }

    [Fact]
    public async Task 検査基準を改訂しても発行済みの検査は当時の規格値で判定され成績書も変わらない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId); // 外径 9.5〜10.5（第1版）
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        var order = (await created.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        Assert.Equal(9.5m, order.Items[0].LowerLimit);
        Assert.Equal(1, order.Items[0].ItemVersion);

        // 発行後に基準を改訂（規格を厳しくし、項目名も変える）
        var revised = await admin.PutAsJsonAsync($"/api/inspection-items/{item.Id}",
            new InspectionItemRequest("INS-01", "外径測定（改訂）", ctx.ProductId, null,
                InspectionType.FinalProduct, 9.9m, 10.1m, 10m, "マイクロメータ", 1));
        revised.EnsureSuccessStatusCode();
        Assert.Equal(2, (await revised.Content.ReadFromJsonAsync<InspectionItemResponse>())!.Version);

        // 測定値10.3は旧規格（9.5〜10.5）では合格、新規格（9.9〜10.1）では不合格。
        // 発行済みの検査は当時の規格で判定されなければならない
        var results = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.3m, null, null) });
        results.EnsureSuccessStatusCode();
        var withResults = (await results.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        Assert.Equal(InspectionJudgment.Pass, withResults.Results[0].Judgment);

        // 成績書の表示元（詳細取得）も当時の規格値・項目名・版数を返す
        var reloaded = await admin.GetFromJsonAsync<InspectionOrderResponse>(
            $"/api/inspection-orders/{order.Id}");
        Assert.Equal(9.5m, reloaded!.Items[0].LowerLimit);
        Assert.Equal(10.5m, reloaded.Items[0].UpperLimit);
        Assert.Equal("ノギス", reloaded.Items[0].Method);
        Assert.Equal("外径測定", reloaded.Items[0].Name);
        Assert.Equal(1, reloaded.Items[0].ItemVersion);
        Assert.Equal("外径測定", reloaded.Results[0].ItemName);

        // 改訂後に発行した検査は新しい基準で判定される
        var lot2 = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);
        var created2 = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot2.Id, null, null, null));
        var order2 = (await created2.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        Assert.Equal(9.9m, order2.Items[0].LowerLimit);
        Assert.Equal(2, order2.Items[0].ItemVersion);
        Assert.Equal("外径測定（改訂）", order2.Items[0].Name);

        var results2 = await admin.PostAsJsonAsync($"/api/inspection-orders/{order2.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.3m, null, null) });
        results2.EnsureSuccessStatusCode();
        var withResults2 = (await results2.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        Assert.Equal(InspectionJudgment.Fail, withResults2.Results[0].Judgment);
    }

    [Fact]
    public async Task 不合格判定でロットが不良になり不適合が自動起票される()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        var order = await created.Content.ReadFromJsonAsync<InspectionOrderResponse>();

        // 規格外の測定値 → 自動で不合格
        await admin.PostAsJsonAsync($"/api/inspection-orders/{order!.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 12.0m, null, null) });
        var judged = await admin.PostAsJsonAsync(
            $"/api/inspection-orders/{order.Id}/judge", new InspectionJudgeRequest(null));
        var judgedBody = await judged.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(InspectionJudgment.Fail, judgedBody!.OverallJudgment);

        // ロットは不良へ
        var lotInfo = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.Defective, lotInfo!.StockStatus);

        // 不適合が自動起票される（発生元＝検査）
        var nonconformances = await admin.GetFromJsonAsync<PagedResult<NonconformanceResponse>>(
            "/api/nonconformances");
        var nonconformance = Assert.Single(nonconformances!.Items);
        Assert.Equal(NonconformanceSource.Inspection, nonconformance.Source);
        Assert.Equal(lot.Id, nonconformance.LotId);
    }

    [Fact]
    public async Task 検査実績の訂正で判定済み指示は再判定が必要になる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        var order = await created.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        var results = await admin.PostAsJsonAsync($"/api/inspection-orders/{order!.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null) });
        var resultId = (await results.Content.ReadFromJsonAsync<InspectionOrderResponse>())!.Results[0].Id;
        await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/judge", new InspectionJudgeRequest(null));

        // 訂正（C-20-50-07）→ 実施中へ戻り、ロットも検査待ちへ戻る
        var corrected = await admin.PutAsJsonAsync(
            $"/api/inspection-orders/{order.Id}/results/{resultId}",
            new InspectionResultCorrectionRequest(12.0m, null, InspectionJudgment.Fail, "測定器の読み間違い"));
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        var correctedBody = await corrected.Content.ReadFromJsonAsync<InspectionOrderResponse>();
        Assert.Equal(InspectionOrderStatus.InProgress, correctedBody!.Status);
        Assert.Null(correctedBody.OverallJudgment);
        var lotInfo = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.AwaitingInspection, lotInfo!.StockStatus);
    }

    [Fact]
    public async Task 不適合の対応指示で保留はロットへ反映されリワークは指図が起票される()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 100m, ctx.MaterialLocationId);

        // 生産で産出ロットを作る（リワーク指図の由来特定のため）
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var posted = await admin.PostAsJsonAsync(
            $"/api/work-orders/{order.WorkOrders[1].Id}/production-records",
            new Core.Contracts.Execution.ProductionRecordRequest(
                10m, 0m, DateTimeOffset.Now, null, ctx.ProductLocationId, false));
        var record = await posted.Content.ReadFromJsonAsync<Core.Contracts.Execution.ProductionRecordResponse>();
        var outputLotId = record!.OutputLotId!.Value;

        // 不適合起票（現場から）
        var reported = await admin.PostAsJsonAsync("/api/nonconformances",
            new NonconformanceCreateRequest(NonconformanceSource.Production, outputLotId,
                order.WorkOrders[1].Id, null, "外観キズ", "作業ミス", null));
        var nc = await reported.Content.ReadFromJsonAsync<NonconformanceResponse>();

        // 対応指示：リワーク → リワーク指図が自動起票される
        var instructed = await admin.PostAsJsonAsync($"/api/nonconformances/{nc!.Id}/instruct",
            new NonconformanceActionRequest(NonconformanceAction.Rework, "再研磨すること"));
        Assert.Equal(HttpStatusCode.OK, instructed.StatusCode);
        var withRework = await instructed.Content.ReadFromJsonAsync<NonconformanceResponse>();
        Assert.NotNull(withRework!.ReworkOrderId);
        var reworkOrder = await admin.GetFromJsonAsync<ManufacturingOrderDetailResponse>(
            $"/api/manufacturing-orders/{withRework.ReworkOrderId}");
        Assert.Equal(ManufacturingOrderType.Rework, reworkOrder!.Order.OrderType);
        Assert.Equal(order.Order.Id, reworkOrder.Order.SourceOrderId);

        // 対応実行記録は現場作業者もできる（Spec.md 7.4 の意図的な例外）。承認は品質管理に限る
        using var operator_ = await TestAuth.CreateUserClientAsync(
            factory, admin, "operator1", "Passw0rd123", MesRoles.Operator);
        var recorded = await operator_.PostAsJsonAsync($"/api/nonconformances/{nc.Id}/record-action",
            new NonconformanceActionRecordRequest("再研磨を実施し外観OK"));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await operator_.PostAsync($"/api/nonconformances/{nc.Id}/approve", null)).StatusCode);

        // 承認でクローズ
        var approved = await admin.PostAsync($"/api/nonconformances/{nc.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var closed = await approved.Content.ReadFromJsonAsync<NonconformanceResponse>();
        Assert.Equal(NonconformanceStatus.Closed, closed!.Status);
    }

    // ---- 不適合の写真（B-40-30-02）----

    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0];
    private static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>先頭だけが本物の画像（形式は中身の先頭で決まるため）</summary>
    private static byte[] FakeImage(byte[] header, int size)
    {
        var bytes = new byte[size];
        header.CopyTo(bytes, 0);
        return bytes;
    }

    private static Task<HttpResponseMessage> PostPhotoAsync(
        HttpClient client, int reportId, byte[] content, string fileName = "photo.jpg", string contentType = "image/jpeg")
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new(contentType);
        return client.PostAsync($"/api/nonconformances/{reportId}/photos",
            new MultipartFormDataContent { { file, "file", fileName } });
    }

    private static async Task<int> ReportNonconformanceAsync(HttpClient client)
    {
        var reported = await client.PostAsJsonAsync("/api/nonconformances", new NonconformanceCreateRequest(
            NonconformanceSource.Production, null, null, null, "外観キズ", null, null));
        reported.EnsureSuccessStatusCode();
        return (await reported.Content.ReadFromJsonAsync<NonconformanceResponse>())!.Id;
    }

    private static async Task CloseNonconformanceAsync(HttpClient admin, int id)
    {
        (await admin.PostAsJsonAsync($"/api/nonconformances/{id}/instruct",
            new NonconformanceActionRequest(NonconformanceAction.Hold, null))).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/nonconformances/{id}/approve", null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task 不適合の写真は中身で形式を決めて保存し枚数だけを一覧に出す()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        // 起票と同じく、追加はロールで絞らない
        using var viewer = await TestAuth.CreateUserClientAsync(factory, admin, "log1", "Passw0rd123", MesRoles.Operator);
        var id = await ReportNonconformanceAsync(viewer);
        var other = await ReportNonconformanceAsync(viewer);

        // 拡張子と申告は JPEG でも、中身が PNG なら PNG
        var png = FakeImage(PngHeader, 3000);
        var added = await PostPhotoAsync(viewer, id, png);
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var photo = (await added.Content.ReadFromJsonAsync<NonconformancePhotoResponse>())!;
        Assert.Equal(("image/png", 3000), (photo.ContentType, photo.SizeBytes));
        Assert.NotNull(photo.UploadedByName);

        // 画像でないもの・空は拒否する
        Assert.Equal(HttpStatusCode.BadRequest, (await PostPhotoAsync(viewer, id, "<svg onload=alert(1)>"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostPhotoAsync(viewer, id, [])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostPhotoAsync(viewer, 9999, png)).StatusCode);

        var got = await admin.GetAsync($"/api/nonconformances/{id}/photos/{photo.Id}");
        Assert.Equal("image/png", got.Content.Headers.ContentType!.MediaType);
        Assert.Equal(png, await got.Content.ReadAsByteArrayAsync());
        // 別の不適合の写真としては取れない・消せない
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/nonconformances/{other}/photos/{photo.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/nonconformances/{other}/photos/{photo.Id}")).StatusCode);

        (await PostPhotoAsync(admin, id, FakeImage(JpegHeader, 10))).EnsureSuccessStatusCode();
        var photos = await admin.GetFromJsonAsync<List<NonconformancePhotoResponse>>($"/api/nonconformances/{id}/photos");
        Assert.Equal(["image/png", "image/jpeg"], photos!.Select(p => p.ContentType));

        var list = (await admin.GetFromJsonAsync<PagedResult<NonconformanceResponse>>("/api/nonconformances"))!.Items;
        Assert.Equal(2, list.Single(n => n.Id == id).PhotoCount);
        Assert.Equal(0, list.Single(n => n.Id == other).PhotoCount);
        Assert.Equal(2, (await admin.GetFromJsonAsync<NonconformanceResponse>($"/api/nonconformances/{id}"))!.PhotoCount);
    }

    [Fact]
    public async Task 不適合の写真の削除は品質管理と登録した本人だけでクローズ後は変えられない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        using var owner = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        using var another = await TestAuth.CreateUserClientAsync(factory, admin, "op2", "Passw0rd123", MesRoles.Operator);
        using var quality = await TestAuth.CreateUserClientAsync(factory, admin, "qc1", "Passw0rd123", MesRoles.QualityControl);
        var id = await ReportNonconformanceAsync(another);
        var urls = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var added = await PostPhotoAsync(owner, id, FakeImage(JpegHeader, 100));
            urls.Add($"/api/nonconformances/{id}/photos/{(await added.Content.ReadFromJsonAsync<NonconformancePhotoResponse>())!.Id}");
        }

        // 起票した人でも、写真を登録した本人でなければ消せない
        Assert.Equal(HttpStatusCode.Forbidden, (await another.DeleteAsync(urls[0])).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(urls[0])).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await quality.DeleteAsync(urls[1])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync(urls[0])).StatusCode);

        await CloseNonconformanceAsync(admin, id);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.DeleteAsync(urls[2])).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await quality.DeleteAsync(urls[2])).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostPhotoAsync(owner, id, FakeImage(JpegHeader, 100))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(urls[2])).StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MesAppDbContext>();
        var logs = await db.AuditLogs.Where(a => a.Action.StartsWith("NonconformancePhoto")).ToListAsync();
        Assert.Equal(3, logs.Count(a => a.Action == "NonconformancePhotoAdd"));
        Assert.Equal(["op1", "qc1"], logs.Where(a => a.Action == "NonconformancePhotoDelete").OrderBy(a => a.Id).Select(a => a.UserName));
        Assert.All(logs, a => Assert.Contains("photoId", a.Detail, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task 不適合の写真は同時に送っても枚数の上限を超えない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var id = await ReportNonconformanceAsync(admin);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => PostPhotoAsync(admin, id, FakeImage(JpegHeader, 1000))));

        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(5, (await admin.GetFromJsonAsync<NonconformanceResponse>($"/api/nonconformances/{id}"))!.PhotoCount);
    }

    [Theory]
    [InlineData(null, null, 5, 2)]
    [InlineData("2", "1", 2, 1)]
    [InlineData("0", "abc", 5, 2)]
    [InlineData("51", "21", 5, 2)]
    public async Task 不適合の写真の上限は設定に従い使えない値なら既定へ落ちる(
        string? maxCount, string? maxSizeMB, int expectedCount, int expectedMB)
    {
        var settings = new Dictionary<string, string>();
        if (maxCount is not null) settings["NonconformancePhotos:MaxCount"] = maxCount;
        if (maxSizeMB is not null) settings["NonconformancePhotos:MaxSizeMB"] = maxSizeMB;
        using var factory = new ApiFactory(settings);
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var limits = (await admin.GetFromJsonAsync<NonconformancePhotoSettingsResponse>("/api/nonconformances/photo-settings"))!;
        Assert.Equal((expectedCount, expectedMB * 1024 * 1024), (limits.MaxCount, limits.MaxSizeBytes));

        var id = await ReportNonconformanceAsync(admin);
        // ちょうど上限は保存でき、1バイトでも超えたら（要求全体が大きいときも）断る
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostPhotoAsync(admin, id, FakeImage(JpegHeader, limits.MaxSizeBytes + 1))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostPhotoAsync(admin, id, FakeImage(JpegHeader, limits.MaxSizeBytes + 200_000))).StatusCode);
        Assert.Equal(HttpStatusCode.Created,
            (await PostPhotoAsync(admin, id, FakeImage(JpegHeader, limits.MaxSizeBytes))).StatusCode);

        // 上限を下げる前に保存した写真（上限を超える枚数・サイズ）は残り、見られる。追加だけを断る
        int oldPhotoId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MesAppDbContext>();
            var old = Enumerable.Range(0, expectedCount).Select(_ => new NonconformancePhoto
            {
                NonconformanceReportId = id,
                Content = FakeImage(JpegHeader, limits.MaxSizeBytes + 1),
                ContentType = "image/jpeg",
                SizeBytes = limits.MaxSizeBytes + 1,
            }).ToList();
            db.NonconformancePhotos.AddRange(old);
            await db.SaveChangesAsync();
            oldPhotoId = old[0].Id;
        }
        Assert.Equal(HttpStatusCode.Conflict, (await PostPhotoAsync(admin, id, FakeImage(JpegHeader, 100))).StatusCode);
        Assert.Equal(limits.MaxSizeBytes + 1,
            (await admin.GetByteArrayAsync($"/api/nonconformances/{id}/photos/{oldPhotoId}")).Length);
        Assert.Equal(expectedCount + 1,
            (await admin.GetFromJsonAsync<List<NonconformancePhotoResponse>>($"/api/nonconformances/{id}/photos"))!.Count);
    }

    [Fact]
    public async Task 特採承認でロットが正常へ戻る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var reported = await admin.PostAsJsonAsync("/api/nonconformances",
            new NonconformanceCreateRequest(NonconformanceSource.Receiving, lot.Id, null, null,
                "軽微な外観不良", null, null));
        var nc = await reported.Content.ReadFromJsonAsync<NonconformanceResponse>();

        // 保留指示 → ロット保留
        await admin.PostAsJsonAsync($"/api/nonconformances/{nc!.Id}/instruct",
            new NonconformanceActionRequest(NonconformanceAction.Hold, null));
        var held = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.OnHold, held!.StockStatus);

        // 特採へ変更 → 対応記録 → 承認でロット正常化（C-30-20-03）
        await admin.PostAsJsonAsync($"/api/nonconformances/{nc.Id}/instruct",
            new NonconformanceActionRequest(NonconformanceAction.SpecialAcceptance, "顧客承認済みのため特採"));
        await admin.PostAsJsonAsync($"/api/nonconformances/{nc.Id}/record-action",
            new NonconformanceActionRecordRequest("特採処理を実施"));
        (await admin.PostAsync($"/api/nonconformances/{nc.Id}/approve", null)).EnsureSuccessStatusCode();
        var released = await admin.GetFromJsonAsync<Core.Contracts.Inventory.LotResponse>(
            $"/api/inventory/lots/{lot.Id}");
        Assert.Equal(LotStockStatus.Normal, released!.StockStatus);
    }

    [Fact]
    public async Task トレースバックとトレースフォワードで部材と製品の連鎖を辿れる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var materialLot = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 100m, ctx.MaterialLocationId);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);

        // 部材投入（トレーサビリティの連鎖を作る）＋最終工程で在庫計上
        (await admin.PostAsJsonAsync($"/api/work-orders/{order.WorkOrders[0].Id}/consumptions",
            new Core.Contracts.Execution.ConsumptionRequest(materialLot.Id, ctx.MaterialLocationId, 20m)))
            .EnsureSuccessStatusCode();
        var posted = await admin.PostAsJsonAsync(
            $"/api/work-orders/{order.WorkOrders[1].Id}/production-records",
            new Core.Contracts.Execution.ProductionRecordRequest(
                10m, 0m, DateTimeOffset.Now, null, ctx.ProductLocationId, false));
        var record = await posted.Content.ReadFromJsonAsync<Core.Contracts.Execution.ProductionRecordResponse>();
        var outputLotId = record!.OutputLotId!.Value;

        // トレースバック：産出ロット → 投入部材ロット（H-30-10-01）
        var back = await admin.GetFromJsonAsync<TraceResponse>($"/api/traceability/{outputLotId}/back");
        Assert.Contains(back!.Nodes, n => n.LotId == materialLot.Id && n.Quantity == 20m);

        // トレースフォワード：部材ロット → 産出ロット（H-30-10-02）
        var forward = await admin.GetFromJsonAsync<TraceResponse>($"/api/traceability/{materialLot.Id}/forward");
        Assert.Contains(forward!.Nodes, n => n.LotId == outputLotId);

        // 履歴閲覧（H-30-10-03〜05）
        var history = await admin.GetFromJsonAsync<LotHistoryResponse>($"/api/traceability/{outputLotId}/history");
        Assert.NotEmpty(history!.ProductionHistory);
        Assert.NotEmpty(history.InventoryHistory);
    }

    [Fact]
    public async Task 統合したロットも系譜として前方追跡できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);

        // 同一品目の部材ロット2つ。sourceをtargetへ統合し、targetだけを工程へ投入する
        var source = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 40m, ctx.MaterialLocationId);
        var target = await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 60m, ctx.MaterialLocationId);
        (await admin.PostAsJsonAsync("/api/inventory/merge",
            new Core.Contracts.Inventory.MergeRequest(source.Id, target.Id, ctx.MaterialLocationId)))
            .EnsureSuccessStatusCode();

        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        (await admin.PostAsJsonAsync($"/api/work-orders/{order.WorkOrders[0].Id}/consumptions",
            new Core.Contracts.Execution.ConsumptionRequest(target.Id, ctx.MaterialLocationId, 20m)))
            .EnsureSuccessStatusCode();
        var posted = await admin.PostAsJsonAsync(
            $"/api/work-orders/{order.WorkOrders[1].Id}/production-records",
            new Core.Contracts.Execution.ProductionRecordRequest(
                10m, 0m, DateTimeOffset.Now, null, ctx.ProductLocationId, false));
        var record = await posted.Content.ReadFromJsonAsync<Core.Contracts.Execution.ProductionRecordResponse>();
        var outputLotId = record!.OutputLotId!.Value;

        // 前方追跡：統合元ロット → 統合先ロット → 産出ロット（統合の系譜がないとここで切れる）
        var forward = await admin.GetFromJsonAsync<TraceResponse>($"/api/traceability/{source.Id}/forward");
        var merged = Assert.Single(forward!.Nodes, n => n.LotId == target.Id);
        Assert.Equal(LotRelationType.Merge, merged.Relation);
        Assert.Equal(40m, merged.Quantity);
        Assert.Contains(merged.Children, n => n.LotId == outputLotId);

        // 後方追跡：産出ロット → 投入した統合先ロット → 統合元ロット
        var back = await admin.GetFromJsonAsync<TraceResponse>($"/api/traceability/{outputLotId}/back");
        var consumed = Assert.Single(back!.Nodes, n => n.LotId == target.Id);
        Assert.Contains(consumed.Children, n => n.LotId == source.Id && n.Relation == LotRelationType.Merge);
    }

    [Fact]
    public async Task ロットの保留と解除が状態履歴に残る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        (await admin.PostAsJsonAsync("/api/inventory/status",
            new Core.Contracts.Inventory.LotStatusRequest(lot.Id, LotStockStatus.OnHold, "異臭の調査のため")))
            .EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/inventory/status",
            new Core.Contracts.Inventory.LotStatusRequest(lot.Id, LotStockStatus.Normal, "調査完了・問題なし")))
            .EnsureSuccessStatusCode();
        // 現在値と同じ変更は履歴を作らない
        (await admin.PostAsJsonAsync("/api/inventory/status",
            new Core.Contracts.Inventory.LotStatusRequest(lot.Id, LotStockStatus.Normal, "重複操作")))
            .EnsureSuccessStatusCode();

        var history = await admin.GetFromJsonAsync<LotHistoryResponse>($"/api/traceability/{lot.Id}/history");
        Assert.Equal(2, history!.StatusHistory.Count);

        var hold = history.StatusHistory[0];
        Assert.Equal(LotStockStatus.Normal, hold.FromStatus);
        Assert.Equal(LotStockStatus.OnHold, hold.ToStatus);
        Assert.Equal(LotStatusChangeSource.Manual, hold.Source);
        Assert.Equal("異臭の調査のため", hold.Reason);
        Assert.NotNull(hold.ChangedByName);

        var release = history.StatusHistory[1];
        Assert.Equal(LotStockStatus.OnHold, release.FromStatus);
        Assert.Equal(LotStockStatus.Normal, release.ToStatus);
        Assert.Equal("調査完了・問題なし", release.Reason);
    }

    [Fact]
    public async Task 検査実績を訂正すると訂正前の記録が訂正履歴として残る()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId); // 外径 9.5〜10.5
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);

        var created = await admin.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        var order = (await created.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;
        var results = await admin.PostAsJsonAsync($"/api/inspection-orders/{order.Id}/results",
            new List<InspectionResultRequest> { new(item.Id, 1, 10.0m, null, null) });
        var resultId = (await results.Content.ReadFromJsonAsync<InspectionOrderResponse>())!.Results[0].Id;

        // 1回目の訂正：10.0 → 11.0（規格外なので不合格へ）
        var corrected = await admin.PutAsJsonAsync(
            $"/api/inspection-orders/{order.Id}/results/{resultId}",
            new InspectionResultCorrectionRequest(11.0m, null, InspectionJudgment.Fail, "測定器の読み違い"));
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        var afterFirst = (await corrected.Content.ReadFromJsonAsync<InspectionOrderResponse>())!;

        var first = Assert.Single(afterFirst.Corrections);
        Assert.Equal(10.0m, first.BeforeMeasuredValue);
        Assert.Equal(InspectionJudgment.Pass, first.BeforeJudgment);
        Assert.Equal(11.0m, first.AfterMeasuredValue);
        Assert.Equal(InspectionJudgment.Fail, first.AfterJudgment);
        Assert.Equal("測定器の読み違い", first.Reason);
        Assert.Equal("INS-01", first.ItemCode);
        Assert.NotNull(first.CorrectedByName);

        // 2回目の訂正：訂正履歴は積み上がり、1回目の記録も残る
        (await admin.PutAsJsonAsync($"/api/inspection-orders/{order.Id}/results/{resultId}",
            new InspectionResultCorrectionRequest(10.2m, null, InspectionJudgment.Pass, "再測定")))
            .EnsureSuccessStatusCode();

        var reloaded = await admin.GetFromJsonAsync<InspectionOrderResponse>(
            $"/api/inspection-orders/{order.Id}");
        Assert.Equal(2, reloaded!.Corrections.Count);
        Assert.Equal(10.0m, reloaded.Corrections[0].BeforeMeasuredValue);
        Assert.Equal(11.0m, reloaded.Corrections[1].BeforeMeasuredValue);
        Assert.Equal(10.2m, reloaded.Corrections[1].AfterMeasuredValue);
        Assert.Equal("再測定", reloaded.Corrections[1].Reason);
        // 実績自体は最新の値になっている
        Assert.Equal(10.2m, reloaded.Results[0].MeasuredValue);
    }

    [Fact]
    public async Task 品質分析サマリで不良集計と不適合状況を取得できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 100m, ctx.MaterialLocationId);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var reason = await admin.PostAsJsonAsync("/api/defect-reasons",
            new Core.Contracts.Masters.DefectReasonRequest("DF-01", "寸法外れ", DefectReasonCategory.Process));
        var reasonId = (await reason.Content.ReadFromJsonAsync<Core.Contracts.Masters.DefectReasonResponse>())!.Id;
        await admin.PostAsJsonAsync($"/api/work-orders/{order.WorkOrders[1].Id}/production-records",
            new Core.Contracts.Execution.ProductionRecordRequest(
                8m, 2m, DateTimeOffset.Now, null, ctx.ProductLocationId, false,
                ScrapQuantity: 1m, ReworkQuantity: 1m,
                Defects: [new(reasonId, 2m)]));
        await admin.PostAsJsonAsync("/api/nonconformances",
            new NonconformanceCreateRequest(NonconformanceSource.Production, null,
                order.WorkOrders[1].Id, null, "不良2個", "設備不調", null));

        var summary = await admin.GetFromJsonAsync<QualitySummaryResponse>("/api/quality/summary");
        var productRow = summary!.ByProduct.Single(r => r.Key == "FG-01");
        Assert.Equal(8m, productRow.GoodQuantity);
        Assert.Equal(2m, productRow.DefectQuantity);
        Assert.Equal(20m, productRow.DefectRate);
        // 廃棄・再作業待ちは不良数の内訳として集計される（不良率の算出には影響しない）
        Assert.Equal(1m, productRow.ScrapQuantity);
        Assert.Equal(1m, productRow.ReworkQuantity);
        // 不良理由別の集計（C-40-10-01）。1理由のみなので構成比は100%
        var reasonRow = Assert.Single(summary.ByDefectReason);
        Assert.Equal("DF-01", reasonRow.Code);
        Assert.Equal(2m, reasonRow.Quantity);
        Assert.Equal(100m, reasonRow.Share);
        Assert.Equal(1, summary.OpenNonconformanceCount);
        Assert.True(summary.NonconformanceByCause.ContainsKey("設備不調"));
        // 直を登録していない運用では「（直なし）」にまとまる
        Assert.Equal(ShiftLabels.NoShift, Assert.Single(summary.ByShift).Key);
    }

    [Fact]
    public async Task 生産実績は記録時の直で固定され直別に不良率を比べられる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 100m, ctx.MaterialLocationId);

        (await admin.PostAsJsonAsync("/api/shifts",
            new Core.Contracts.Masters.ShiftRequest("D", "昼勤", new TimeOnly(6, 0), new TimeOnly(18, 0))))
            .EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/shifts",
            new Core.Contracts.Masters.ShiftRequest("N", "夜勤", new TimeOnly(18, 0), new TimeOnly(6, 0))))
            .EnsureSuccessStatusCode();

        // 昼勤の時間帯の実績（開始時刻から直を引く）
        var dayOrder = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        (await admin.PostAsJsonAsync($"/api/work-orders/{dayOrder.WorkOrders[1].Id}/production-records",
            new Core.Contracts.Execution.ProductionRecordRequest(
                10m, 0m, AtLocalTime(10, 0), null, ctx.ProductLocationId, false)))
            .EnsureSuccessStatusCode();

        // 夜勤の時間帯（日跨ぎの手前側）の実績
        var nightOrder = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);
        var nightPost = await admin.PostAsJsonAsync(
            $"/api/work-orders/{nightOrder.WorkOrders[1].Id}/production-records",
            new Core.Contracts.Execution.ProductionRecordRequest(
                6m, 4m, AtLocalTime(22, 0), null, ctx.ProductLocationId, false));
        nightPost.EnsureSuccessStatusCode();
        var nightRecord = (await nightPost.Content
            .ReadFromJsonAsync<Core.Contracts.Execution.ProductionRecordResponse>())!;

        // 記録した直は集計だけでなく実績照会でも辿れる（どの直に入った実績かを現場が確認できる）
        Assert.Equal("N", nightRecord.ShiftCode);
        var listed = await admin.GetFromJsonAsync<List<Core.Contracts.Execution.ProductionRecordResponse>>(
            $"/api/work-orders/{nightOrder.WorkOrders[1].Id}/production-records");
        Assert.Equal("夜勤", Assert.Single(listed!).ShiftName);

        // ロット履歴にも作業者と並べて出す（H-30-10-03）
        var history = await admin.GetFromJsonAsync<LotHistoryResponse>(
            $"/api/traceability/{nightRecord.OutputLotId}/history");
        Assert.Contains("直: N 夜勤", Assert.Single(history!.ProductionHistory), StringComparison.Ordinal);

        // 数量を訂正しても直は動かない（記録時に固定した値）
        var corrected = await admin.PutAsJsonAsync($"/api/production-records/{nightRecord.Id}",
            new Core.Contracts.Execution.ProductionRecordCorrectionRequest(6m, 4m, "検査結果の反映"));
        corrected.EnsureSuccessStatusCode();
        Assert.Equal("N", (await corrected.Content
            .ReadFromJsonAsync<Core.Contracts.Execution.ProductionRecordResponse>())!.ShiftCode);

        var summary = await admin.GetFromJsonAsync<QualitySummaryResponse>("/api/quality/summary");
        var day = summary!.ByShift.Single(r => r.Key == "D 昼勤");
        var night = summary.ByShift.Single(r => r.Key == "N 夜勤");
        Assert.Equal(0m, day.DefectRate);
        Assert.Equal(40m, night.DefectRate);

        // 直の時間帯定義を変えても、記録済みの実績の直は動かない（Spec.md 5.7）
        var shifts = await admin.GetFromJsonAsync<List<Core.Contracts.Masters.ShiftResponse>>("/api/shifts");
        var nightId = shifts!.Single(s => s.Code == "N").Id;
        (await admin.PutAsJsonAsync($"/api/shifts/{nightId}",
            new Core.Contracts.Masters.ShiftRequest("N", "夜勤", new TimeOnly(18, 0), new TimeOnly(6, 0))))
            .EnsureSuccessStatusCode();
        var after = await admin.GetFromJsonAsync<QualitySummaryResponse>("/api/quality/summary");
        Assert.Equal(40m, after!.ByShift.Single(r => r.Key == "N 夜勤").DefectRate);
    }

    /// <summary>その日の指定時刻（サーバーのローカル時刻）。直の判定は工場のローカル時刻で行うため</summary>
    private static DateTimeOffset AtLocalTime(int hour, int minute) =>
        new(DateTime.Today.AddHours(hour).AddMinutes(minute), DateTimeOffset.Now.Offset);

    [Fact]
    public async Task 品質系操作は担当ロールのみ実行できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        var item = await CreateFinalInspectionItemAsync(admin, ctx.ProductId);
        var lot = await Phase3TestData.ReceiveAsync(admin, ctx.ProductId, 100m, ctx.ProductLocationId);
        using var operator_ = await TestAuth.CreateUserClientAsync(
            factory, admin, "operator1", "Passw0rd123", MesRoles.Operator);
        using var qc = await TestAuth.CreateUserClientAsync(
            factory, admin, "qc1", "Passw0rd123", MesRoles.QualityControl);
        using var qa = await TestAuth.CreateUserClientAsync(
            factory, admin, "qa1", "Passw0rd123", MesRoles.QualityAssurance);

        // 作業者は検査指示を発行できない／不適合の起票はできる
        var byOperator = await operator_.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, null, null));
        Assert.Equal(HttpStatusCode.Forbidden, byOperator.StatusCode);
        var ncByOperator = await operator_.PostAsJsonAsync("/api/nonconformances",
            new NonconformanceCreateRequest(NonconformanceSource.Production, lot.Id, null, null, "逸脱", null, null));
        Assert.Equal(HttpStatusCode.Created, ncByOperator.StatusCode);

        // 品質管理は検査指示を発行できる／出荷判定はできない
        var byQc = await qc.PostAsJsonAsync("/api/inspection-orders",
            new InspectionOrderCreateRequest(InspectionOrderType.FinalProduct, lot.Id, null, [item.Id], null));
        Assert.Equal(HttpStatusCode.Created, byQc.StatusCode);
        var judgeByQc = await qc.PostAsJsonAsync("/api/shipment-judgments",
            new ShipmentJudgmentCreateRequest(lot.Id, null, ShipmentJudgmentResult.Approved, null));
        Assert.Equal(HttpStatusCode.Forbidden, judgeByQc.StatusCode);

        // 品質保証は出荷判定できる
        var judgeByQa = await qa.PostAsJsonAsync("/api/shipment-judgments",
            new ShipmentJudgmentCreateRequest(lot.Id, null, ShipmentJudgmentResult.Approved, null));
        Assert.Equal(HttpStatusCode.Created, judgeByQa.StatusCode);
    }

    [Fact]
    public async Task 不良理由別の集計が多い順に累積構成比を持つ()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(admin);
        await Phase3TestData.ReceiveAsync(admin, ctx.MaterialId, 100m, ctx.MaterialLocationId);
        var order = await Phase3TestData.CreateReleasedOrderAsync(admin, ctx.ProductId, 10m);

        async Task<int> CreateReasonAsync(string code, string name)
        {
            var response = await admin.PostAsJsonAsync("/api/defect-reasons",
                new Core.Contracts.Masters.DefectReasonRequest(code, name, DefectReasonCategory.Process));
            response.EnsureSuccessStatusCode();
            return (await response.Content
                .ReadFromJsonAsync<Core.Contracts.Masters.DefectReasonResponse>())!.Id;
        }

        var major = await CreateReasonAsync("DF-01", "寸法外れ");
        var minor = await CreateReasonAsync("DF-02", "キズ");
        (await admin.PostAsJsonAsync($"/api/work-orders/{order.WorkOrders[1].Id}/production-records",
                new Core.Contracts.Execution.ProductionRecordRequest(
                    2m, 8m, DateTimeOffset.Now, null, ctx.ProductLocationId, false,
                    Defects: [new(major, 6m), new(minor, 2m)])))
            .EnsureSuccessStatusCode();

        var summary = await admin.GetFromJsonAsync<QualitySummaryResponse>("/api/quality/summary");

        // 多い順に並び、累積構成比は最後で100%になる（パレート図として読む。C-40-10-01）
        Assert.Equal("DF-01", summary!.ByDefectReason[0].Code);
        Assert.Equal(75m, summary.ByDefectReason[0].Share);
        Assert.Equal(75m, summary.ByDefectReason[0].CumulativeShare);
        Assert.Equal(25m, summary.ByDefectReason[1].Share);
        Assert.Equal(100m, summary.ByDefectReason[1].CumulativeShare);
    }
}
