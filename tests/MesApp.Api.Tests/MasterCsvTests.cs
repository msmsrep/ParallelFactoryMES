using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Common;
using MesApp.Core.Contracts.Dashboard;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Contracts.Maintenance;
using MesApp.Core.Contracts.Masters;
using MesApp.Core.Contracts.Planning;
using MesApp.Core.Contracts.Users;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MesApp.Api.Tests;

public class MasterCsvTests
{
    [Fact]
    public async Task 品目をCSVで一括登録して出力できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var csv = """
            Code,Name,Unit,Specification,Type,StandardDefectRate,IsActive
            P-001,テスト製品,個,規格A,Product,1.5,true
            P-002,部材A,kg,,Material,0,true
            P-003,"カンマ, と ""引用符"" を含む名前",個,,SemiFinished,2,true
            """;
        var result = await ImportAsync(client, "products", csv);
        Assert.True(result.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        Assert.Equal(3, result.DataRows);
        Assert.Equal(3, result.Created);
        Assert.Equal(0, result.Updated);

        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        Assert.Equal(3, products!.Count);
        Assert.Equal("カンマ, と \"引用符\" を含む名前", products.Single(p => p.Code == "P-003").Name);

        // 出力はUTF-8 BOM付き（Excelでの文字化け回避）で、取り込んだ内容が復元できる
        var export = await client.GetAsync("/api/masters/csv/products");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var bytes = await export.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("Code,Name,Unit,Specification,Type,StandardDefectRate,DefaultLocationCode,IsActive,AdjustApprovalThreshold\r\n", text);
        Assert.Contains("P-001,テスト製品,個,規格A,Product,1.5,,true", text);
        Assert.Contains("\"カンマ, と \"\"引用符\"\" を含む名前\"", text);
    }

    [Fact]
    public async Task 調整の承認のしきい値は単票APIとCSVで登録でき_列を省くと保たれ空欄で外れる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        // 単票API：0以下は入力不正、正の数は保存される
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/products",
            new ProductRequest("P-000", "不正", "個", null, ProductType.Material, 0m, AdjustApprovalThreshold: 0m))).StatusCode);
        var created = await client.PostAsJsonAsync("/api/products",
            new ProductRequest("P-API", "単票", "個", null, ProductType.Material, 0m, AdjustApprovalThreshold: 5m));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var apiProduct = (await created.Content.ReadFromJsonAsync<ProductResponse>())!;
        Assert.Equal(5m, apiProduct.AdjustApprovalThreshold);

        // 単票APIの更新：省くと今の値のまま、Clear で外れる（この項目を知らない連携先の更新で承認が外れない）
        async Task<decimal?> PutAsync(decimal? threshold, bool clear)
        {
            var put = await client.PutAsJsonAsync($"/api/products/{apiProduct.Id}", new ProductRequest(
                "P-API", "単票", "個", null, ProductType.Material, 0m,
                AdjustApprovalThreshold: threshold, ClearAdjustApprovalThreshold: clear));
            put.EnsureSuccessStatusCode();
            return (await put.Content.ReadFromJsonAsync<ProductResponse>())!.AdjustApprovalThreshold;
        }
        Assert.Equal(5m, await PutAsync(null, clear: false));
        Assert.Equal(7m, await PutAsync(7m, clear: false));
        Assert.Null(await PutAsync(null, clear: true));

        // CSV：0 は入力不正
        var invalid = await ImportAsync(client, "products", "Code,Name,Unit,AdjustApprovalThreshold\nP-001,部材,kg,0\n");
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 2 && e.Message.Contains("AdjustApprovalThreshold"));

        Assert.True((await ImportAsync(client, "products", "Code,Name,Unit,AdjustApprovalThreshold\nP-001,部材,kg,2.5\n")).Succeeded);
        async Task<decimal?> ThresholdAsync() =>
            (await client.GetFromJsonAsync<List<ProductResponse>>("/api/products"))!.Single(p => p.Code == "P-001").AdjustApprovalThreshold;
        Assert.Equal(2.5m, await ThresholdAsync());

        // 出力して取り込み直すと値が戻る
        var text = await client.GetStringAsync("/api/masters/csv/products");
        Assert.EndsWith(",true,2.5", text.Split("\r\n").Single(l => l.StartsWith("P-001,")));
        Assert.True((await ImportAsync(client, "products", text.TrimStart('\uFEFF'))).Succeeded);
        Assert.Equal(2.5m, await ThresholdAsync());

        // 列を省くと今の値のまま、空欄で承認しない（null）
        Assert.True((await ImportAsync(client, "products", "Code,Name,Unit\nP-001,部材,kg\n")).Succeeded);
        Assert.Equal(2.5m, await ThresholdAsync());
        Assert.True((await ImportAsync(client, "products", "Code,Name,Unit,AdjustApprovalThreshold\nP-001,部材,kg,\n")).Succeeded);
        Assert.Null(await ThresholdAsync());
    }

    [Fact]
    public async Task 既存コードの行は更新され列を省くと現在値が保たれる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        await MasterTests.CreateProductAsync(client, "P-001", "旧名称", ProductType.Product);

        // Unit列などを省いたCSVでも、既存の値はそのまま残る
        var result = await ImportAsync(client, "products", """
            Code,Name,Unit
            P-001,新名称,個
            """);
        Assert.True(result.Succeeded);
        Assert.Equal(0, result.Created);
        Assert.Equal(1, result.Updated);

        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        var product = Assert.Single(products!);
        Assert.Equal("新名称", product.Name);
        Assert.Equal(ProductType.Product, product.Type);

        // IsActive=false で無効化できる
        var deactivated = await ImportAsync(client, "products", """
            Code,Name,Unit,IsActive
            P-001,新名称,個,false
            """);
        Assert.True(deactivated.Succeeded);
        var active = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        Assert.Empty(active!);
    }

    [Fact]
    public async Task エラー行があると全件ロールバックされ行番号付きで返る()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var result = await ImportAsync(client, "products", """
            Code,Name,Unit,Type,StandardDefectRate
            P-001,正しい行,個,Product,0
            P-002,,個,Product,0
            P-003,区分が不正,個,Unknown,0
            P-004,不良率が範囲外,個,Product,200
            P-001,コード重複,個,Product,0
            """);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.Created);
        Assert.Contains(result.Errors, e => e.Line == 3 && e.Message.Contains("Name"));
        Assert.Contains(result.Errors, e => e.Line == 4 && e.Message.Contains("Type"));
        Assert.Contains(result.Errors, e => e.Line == 5 && e.Message.Contains("StandardDefectRate"));
        Assert.Contains(result.Errors, e => e.Line == 6 && e.Message.Contains("複数行"));

        // 正しい行も含めて1件も登録されない
        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products?includeInactive=true");
        Assert.Empty(products!);
    }

    [Fact]
    public async Task 検証のみの取込はDBに反映されない()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var result = await ImportAsync(client, "processes", """
            Code,Name,Category
            PR-01,組立,InHouse
            """, dryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.DryRun);
        Assert.Equal(1, result.Created);
        var processes = await client.GetFromJsonAsync<List<ProcessResponse>>("/api/processes?includeInactive=true");
        Assert.Empty(processes!);
    }

    [Fact]
    public async Task 必須列が無いCSVは取り込まれない()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var result = await ImportAsync(client, "products", """
            Code,Name
            P-001,単位列なし
            """);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Message.Contains("Unit"));
    }

    [Fact]
    public async Task 英語では列の案内と取込エラーが英語で返り列キーは変わらない()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");

        var kinds = await client.GetFromJsonAsync<List<CsvKindInfo>>("/api/masters/csv/kinds");
        var products = kinds!.Single(k => k.Kind == "products");
        Assert.Equal("Items", products.Label);
        var code = products.Columns.Single(c => c.Name == "Code");
        Assert.Equal(("Item code", "Updated if it matches an existing code, otherwise created"), (code.Label, code.Note));
        var actuals = await client.GetFromJsonAsync<List<CsvKindInfo>>("/api/actuals/csv/kinds");
        Assert.Equal("Receiving", actuals!.Single(k => k.Kind == "receiving").Label);

        var result = await ImportAsync(client, "products", """
            Code,Name,Unit,Type,StandardDefectRate
            P-001,,個,Product,0
            P-002,範囲外,個,Product,200
            P-003,正しい行,個,Product,0
            P-003,コード重複,個,Product,0
            """);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Line == 2 && e.Message == "Name is required.");
        Assert.Contains(result.Errors, e => e.Line == 3 && e.Message == "StandardDefectRate must be 99.99 or less ('200').");
        Assert.Contains(result.Errors, e => e.Line == 5 && e.Message == "Item code 'P-003' appears on multiple rows.");
    }

    [Fact]
    public async Task ShiftJISのCSVと日本語ラベルを取り込める()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var csv = "Code,Name,Unit,Type\r\nP-100,日本語の品目名,個,部材\r\n";
        var content = new ByteArrayContent(Encoding.GetEncoding(932).GetBytes(csv));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        var response = await client.PostAsync("/api/masters/csv/products", content);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<CsvImportResult>();

        Assert.True(result!.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        var product = Assert.Single(products!);
        Assert.Equal("日本語の品目名", product.Name);
        Assert.Equal(ProductType.Material, product.Type);
    }

    [Fact]
    public async Task 循環するMBOMはCSVでも取り込めない()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            FG-01,完成品,個,Product
            SF-01,半製品,個,SemiFinished
            """)).Succeeded);

        // 同じファイルの後の行が前の行と循環するのも捕まえる（単票APIと同じ判定。Spec.md 7.4）
        var result = await ImportAsync(client, "bom", """
            ParentProductCode,ChildProductCode,QuantityPer
            FG-01,SF-01,1
            SF-01,FG-01,1
            """);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Line == 3 && e.Message.Contains("SF-01 → FG-01 → SF-01"));
    }

    [Fact]
    public async Task 代替部品グループの整合はCSVでも確かめる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            FG-01,完成品,個,Product
            RM-01,主材料,個,Material
            RM-02,代替部材,個,Material
            """)).Succeeded);

        // 単票APIと同じ判定（ProductStructurePolicy）。主材料の無いグループは取り込めない
        var result = await ImportAsync(client, "bom", """
            ParentProductCode,ChildProductCode,QuantityPer,AlternativeGroup,IsAlternative
            FG-01,RM-01,1,GRP-1,true
            FG-01,RM-02,1,GRP-1,true
            """);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Line == 2 && e.Message.Contains("GRP-1") && e.Message.Contains("FG-01"));
    }

    [Fact]
    public async Task MBOMと工順をコード指定のCSVで一括登録できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var setup = await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            FG-01,完成品,個,Product
            RM-01,部材1,個,Material
            RM-02,部材2,個,Material
            """);
        Assert.True(setup.Succeeded);
        Assert.True((await ImportAsync(client, "processes", """
            Code,Name,Category
            PR-01,加工,InHouse
            PR-02,組立,InHouse
            """)).Succeeded);

        var bom = await ImportAsync(client, "bom", """
            ParentProductCode,ChildProductCode,QuantityPer,MakeOrBuy,AlternativeGroup,RoutingSequence
            FG-01,RM-01,2,InHouse,,1
            FG-01,RM-02,1.5,Outsourced,ALT-1,
            """);
        Assert.True(bom.Succeeded, string.Join(" / ", bom.Errors.Select(e => e.Message)));
        Assert.Equal(1, bom.Created);

        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        var parentId = products!.Single(p => p.Code == "FG-01").Id;
        var bomLines = await client.GetFromJsonAsync<List<BomItemResponse>>($"/api/products/{parentId}/bom");
        Assert.Equal(2, bomLines!.Count);
        Assert.Equal(1.5m, bomLines.Single(b => b.ChildProductCode == "RM-02").QuantityPer);
        // 消費工程は空なら未指定（最終工程で消費）
        Assert.Equal(1, bomLines.Single(b => b.ChildProductCode == "RM-01").RoutingSequence);
        Assert.Null(bomLines.Single(b => b.ChildProductCode == "RM-02").RoutingSequence);

        var routing = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,StandardWorkMinutes,StandardSetupMinutes,ControlItems
            FG-01,1,PR-01,30,10,温度
            FG-01,2,PR-02,20,5,
            """);
        Assert.True(routing.Succeeded, string.Join(" / ", routing.Errors.Select(e => e.Message)));
        var steps = await client.GetFromJsonAsync<List<RoutingStepResponse>>($"/api/products/{parentId}/routing");
        Assert.Equal(2, steps!.Count);
        Assert.Equal("PR-01", steps[0].ProcessCode);
        Assert.Equal("温度", steps[0].ControlItems);

        // 同じ品目を再取込すると工順は一括置換される
        var replaced = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,StandardWorkMinutes
            FG-01,1,PR-02,15
            """);
        Assert.True(replaced.Succeeded);
        Assert.Equal(1, replaced.Updated);
        steps = await client.GetFromJsonAsync<List<RoutingStepResponse>>($"/api/products/{parentId}/routing");
        Assert.Equal("PR-02", Assert.Single(steps!).ProcessCode);

        // 未登録コードの参照はエラー
        var unknown = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode
            FG-01,1,PR-99
            """);
        Assert.False(unknown.Succeeded);
        Assert.Contains(unknown.Errors, e => e.Message.Contains("PR-99"));
    }

    [Fact]
    public async Task チェックリストは同一コードの複数行が1件にまとまる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var result = await ImportAsync(client, "checklists", """
            Code,Name,Category,IsActive,Sequence,Text,IsRequired
            CL-01,始業前点検,Setup,true,1,安全カバー確認,true
            CL-01,始業前点検,Setup,true,2,油量確認,false
            CL-02,HSE点検,Hse,true,1,保護具の着用,true
            """);
        Assert.True(result.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        Assert.Equal(2, result.Created);

        var checklists = await client.GetFromJsonAsync<List<ChecklistResponse>>("/api/checklists");
        var checklist = checklists!.Single(c => c.Code == "CL-01");
        Assert.Equal(2, checklist.Items.Count);
        Assert.Equal("油量確認", checklist.Items[1].Text);
        Assert.False(checklist.Items[1].IsRequired);

        // 再取込で項目は一括置換される
        var replaced = await ImportAsync(client, "checklists", """
            Code,Name,Category,Sequence,Text,IsRequired
            CL-01,始業前点検,Setup,1,安全カバー確認,true
            """);
        Assert.True(replaced.Succeeded);
        Assert.Equal(1, replaced.Updated);
        checklists = await client.GetFromJsonAsync<List<ChecklistResponse>>("/api/checklists");
        Assert.Single(checklists!.Single(c => c.Code == "CL-01").Items);
    }

    [Fact]
    public async Task 検査項目は基準が変わる更新で版数が上がる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        Assert.True((await ImportAsync(client, "processes", """
            Code,Name,Category
            PR-01,加工,InHouse
            """)).Succeeded);
        Assert.True((await ImportAsync(client, "inspection-items", """
            Code,Name,TargetProcessCode,Type,LowerLimit,UpperLimit,StandardValue,Method,SamplingCount
            INS-01,外径測定,PR-01,InProcess,9.5,10.5,10,ノギス,5
            """)).Succeeded);

        // 名称だけの変更では版数は上がらない
        Assert.True((await ImportAsync(client, "inspection-items", """
            Code,Name,Type,LowerLimit,UpperLimit,StandardValue,Method,SamplingCount
            INS-01,外径測定（改称）,InProcess,9.5,10.5,10,ノギス,5
            """)).Succeeded);
        var items = await client.GetFromJsonAsync<List<InspectionItemResponse>>("/api/inspection-items");
        Assert.Equal(1, items!.Single().Version);

        // 規格値の変更で版数が上がる（C-10-10-03）
        Assert.True((await ImportAsync(client, "inspection-items", """
            Code,Name,Type,LowerLimit,UpperLimit,StandardValue,Method,SamplingCount
            INS-01,外径測定（改称）,InProcess,9,11,10,マイクロメータ,10
            """)).Succeeded);
        items = await client.GetFromJsonAsync<List<InspectionItemResponse>>("/api/inspection-items");
        Assert.Equal(2, items!.Single().Version);

        // 単票APIと同じ条件で弾く：下限＞上限・基準値が規格外・工程内検査以外で工程を指定・対象なし
        var invalid = await ImportAsync(client, "inspection-items", """
            Code,Name,TargetProcessCode,Type,LowerLimit,UpperLimit,StandardValue
            INS-02,逆転,PR-01,InProcess,10,1,
            INS-03,基準値外,PR-01,InProcess,1,2,3
            INS-04,受入に工程,PR-01,Receiving,,,
            INS-05,対象なし,,InProcess,,,
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 2 && e.Message.Contains("下限"));
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("基準値"));
        Assert.Contains(invalid.Errors, e => e.Line == 4 && e.Message.Contains("工程内検査の基準だけ"));
        Assert.Contains(invalid.Errors, e => e.Line == 5 && e.Message.Contains("対象品目か対象工程"));

        // 必要スキルはコードで指定する。発行時に写す値なので、変えると版数が上がる
        Assert.True((await ImportAsync(client, "skills", """
            Code,Name,Type,RequiresExpiry
            SK-QC,検査員認定,Certification,false
            """)).Succeeded);
        Assert.True((await ImportAsync(client, "inspection-items", """
            Code,Name,Type,LowerLimit,UpperLimit,StandardValue,Method,SamplingCount,RequiredSkillCode
            INS-01,外径測定（改称）,InProcess,9,11,10,マイクロメータ,10,SK-QC
            """)).Succeeded);
        var withSkill = (await client.GetFromJsonAsync<List<InspectionItemResponse>>("/api/inspection-items"))!.Single();
        Assert.Equal("SK-QC", withSkill.RequiredSkillCode);
        Assert.Equal(3, withSkill.Version);
        var unknown = await ImportAsync(client, "inspection-items", """
            Code,Name,Type,RequiredSkillCode
            INS-01,外径測定（改称）,InProcess,SK-NONE
            """);
        Assert.False(unknown.Succeeded);
    }

    [Fact]
    public async Task ユーザーとスキル割当をCSVで一括登録できる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);

        Assert.True((await ImportAsync(admin, "skills", """
            Code,Name,Type,RequiresExpiry
            SK-01,溶接資格,Certification,true
            """)).Succeeded);

        var users = await ImportAsync(admin, "users", """
            UserName,DisplayName,Roles,IsActive,InitialPassword
            worker1,作業者1,Operator;QualityControl,true,Passw0rd123
            worker2,作業者2,Operator,true,Passw0rd123
            """);
        Assert.True(users.Succeeded, string.Join(" / ", users.Errors.Select(e => e.Message)));
        Assert.Equal(2, users.Created);

        var list = await admin.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users");
        var worker1 = list!.Single(u => u.UserName == "worker1");
        Assert.Equal(["Operator", "QualityControl"], worker1.Roles.Order());
        Assert.True(worker1.MustChangePassword);

        // 登録したパスワードでログインできる
        using var workerClient = factory.CreateClient();
        await TestAuth.LoginAsync(workerClient, "worker1", "Passw0rd123");

        // スキル割当
        var skills = await ImportAsync(admin, "user-skills", """
            UserName,SkillCode,AcquiredOn,ExpiresOn
            worker1,SK-01,2024-04-01,2027/03/31
            """);
        Assert.True(skills.Succeeded, string.Join(" / ", skills.Errors.Select(e => e.Message)));
        var assigned = await admin.GetFromJsonAsync<List<UserSkillResponse>>($"/api/users/{worker1.Id}/skills");
        Assert.Equal(new DateOnly(2024, 4, 1), Assert.Single(assigned!).AcquiredOn);

        // 弱いパスワードや不明なロールはエラー
        var invalid = await ImportAsync(admin, "users", """
            UserName,DisplayName,Roles,InitialPassword
            worker3,作業者3,UnknownRole,short
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Message.Contains("UnknownRole"));
    }

    [Fact]
    public async Task 権限のないユーザーは取込できずユーザーCSVは管理者専用()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        using var operator_ = await TestAuth.CreateUserClientAsync(
            factory, admin, "operator1", "Passw0rd123", MesRoles.Operator);
        using var manager = await TestAuth.CreateUserClientAsync(
            factory, admin, "manager1", "Passw0rd123", MesRoles.ProductionManager);

        // 参照は誰でも可、取込はマスタ更新権限が必要
        Assert.Equal(HttpStatusCode.OK, (await operator_.GetAsync("/api/masters/csv/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await PostCsvAsync(operator_, "products", "Code,Name,Unit\nP-1,x,個\n")).StatusCode);

        // 生産管理担当者はマスタを取り込めるが、ユーザーCSVは扱えない
        Assert.Equal(HttpStatusCode.OK,
            (await PostCsvAsync(manager, "products", "Code,Name,Unit\nP-1,x,個\n")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync("/api/masters/csv/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await PostCsvAsync(manager, "users", "UserName,DisplayName\nu1,ユーザー1\n")).StatusCode);

        // スキル・資格は単票APIが管理者専用のため、CSV取込も管理者専用（参照は可）
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/masters/csv/skills")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await PostCsvAsync(manager, "skills", "Code,Name\nS-1,溶接\n")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await PostCsvAsync(admin, "skills", "Code,Name\nS-1,溶接\n")).StatusCode);
    }

    [Fact]
    public async Task 対応していない種別は404を返す()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/masters/csv/unknown")).StatusCode);

        var kinds = await client.GetFromJsonAsync<List<CsvKindInfo>>("/api/masters/csv/kinds");
        Assert.Contains(kinds!, k => k.Kind == "products");
        Assert.Contains(kinds!, k => k.Kind == "users" && k.UserAdminOnly);
    }

    [Fact]
    public async Task サンプルCSVがファイル名の順にそのまま取り込める()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var directory = FindSampleDirectory();
        var files = Directory.GetFiles(directory, "*.csv").OrderBy(f => f, StringComparer.Ordinal).ToList();
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            // 01_processes.csv → processes（ファイル名の番号は取込順のガイド）
            var kind = Path.GetFileNameWithoutExtension(file).Split('_', 2)[1];
            var result = await ImportAsync(client, kind, await File.ReadAllTextAsync(file));
            Assert.True(result.Succeeded,
                $"{Path.GetFileName(file)}: {string.Join(" / ", result.Errors.Select(e => $"{e.Line}行目 {e.Message}"))}");
            Assert.Equal(result.Created + result.Updated > 0, result.DataRows > 0);
        }

        // 参照が解決され、製造指図を工程展開できる状態（工順が登録済み）になっている
        var products = (await client.GetFromJsonAsync<List<ProductResponse>>("/api/products"))!;
        var pump = products.Single(p => p.Code == "FG-1000");
        var bom = await client.GetFromJsonAsync<List<BomItemResponse>>($"/api/products/{pump.Id}/bom");
        Assert.Equal(7, bom!.Count);
        Assert.Single(bom, b => b.IsAlternative);
        var routing = await client.GetFromJsonAsync<List<RoutingStepResponse>>($"/api/products/{pump.Id}/routing");
        Assert.Equal(3, routing!.Count);
        Assert.All(routing, step => Assert.False(string.IsNullOrEmpty(step.ProcessCode)));

        // 2回目の取込は全件更新になる（同じファイルを取り込み直しても増えない）
        var again = await ImportAsync(client, "products",
            await File.ReadAllTextAsync(files.Single(f => f.Contains("products"))));
        Assert.True(again.Succeeded);
        Assert.Equal(0, again.Created);
        var reloaded = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        Assert.Equal(products.Count, reloaded!.Count);

        // 続けて実績のサンプル（samples/actual-csv）もファイル名の順に取り込める
        foreach (var file in Directory.GetFiles(FindSampleDirectory("actual-csv"), "*.csv")
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var kind = Path.GetFileNameWithoutExtension(file).Split('_', 2)[1];
            var content = new StringContent(await File.ReadAllTextAsync(file), Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/csv") { CharSet = "utf-8" };
            var response = await client.PostAsync($"/api/actuals/csv/{kind}", content);
            response.EnsureSuccessStatusCode();
            var result = (await response.Content.ReadFromJsonAsync<CsvImportResult>())!;
            Assert.True(result.Succeeded,
                $"{Path.GetFileName(file)}: {string.Join(" / ", result.Errors.Select(e => $"{e.Line}行目 {e.Message}"))}");
            Assert.True(result.Created > 0, Path.GetFileName(file));
        }
    }

    /// <summary>テスト実行ディレクトリから遡って samples/{name} を探す</summary>
    private static string FindSampleDirectory(string name = "master-csv")
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var samples = Path.Combine(directory.FullName, "samples", name);
            if (Directory.Exists(samples))
            {
                return samples;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException($"samples/{name} が見つかりません。");
    }

    [Fact]
    public async Task 画面と同じファイルアップロード形式で取り込める()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        // 画面（InputFile）からは multipart/form-data で送られる
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("Code,Name,Unit\r\nP-001,製品1,個\r\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "products.csv");

        var response = await client.PostAsync("/api/masters/csv/products", form);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<CsvImportResult>();
        Assert.True(result!.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        Assert.Equal(1, result.Created);

        // ファイル未選択のフォームは400
        using var empty = new MultipartFormDataContent { { new StringContent("true"), "dryRun" } };
        var noFile = await client.PostAsync("/api/masters/csv/products", empty);
        Assert.Equal(HttpStatusCode.BadRequest, noFile.StatusCode);
    }

    [Fact]
    public async Task テンプレートはヘッダー行のみを返す()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var response = await client.GetAsync("/api/masters/csv/locations/template");
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Equal("Code,WorkCenterCode,AreaType,ShelfNo,IsActive\r\n", text);
    }

    [Fact]
    public async Task 不良理由マスタをCSVで入出力できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        // テンプレートの列順（英語固定）
        var template = await client.GetAsync("/api/masters/csv/defect-reasons/template");
        template.EnsureSuccessStatusCode();
        var bytes = await template.Content.ReadAsByteArrayAsync();
        Assert.Equal("Code,Name,Category,IsActive\r\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));

        // 取込（新規2件）。区分は日本語ラベルでも受け付ける
        var result = await ImportAsync(client, "defect-reasons",
            "Code,Name,Category,IsActive\nDF-01,寸法外れ,Process,true\nDF-02,キズ,材質・部材,true\n");
        Assert.Equal(2, result.Created);
        Assert.Equal(0, result.Updated);
        Assert.Empty(result.Errors);

        // 同じコードは更新になる
        var again = await ImportAsync(client, "defect-reasons",
            "Code,Name,Category,IsActive\nDF-01,寸法外れ（外径）,Equipment,true\n");
        Assert.Equal(0, again.Created);
        Assert.Equal(1, again.Updated);

        var reasons = await client.GetFromJsonAsync<List<DefectReasonResponse>>("/api/defect-reasons");
        Assert.Equal(2, reasons!.Count);
        var updated = reasons.Single(r => r.Code == "DF-01");
        Assert.Equal("寸法外れ（外径）", updated.Name);
        Assert.Equal(DefectReasonCategory.Equipment, updated.Category);
        Assert.Equal(DefectReasonCategory.Material, reasons.Single(r => r.Code == "DF-02").Category);

        // 出力は取込した内容を返す
        var export = await client.GetAsync("/api/masters/csv/defect-reasons");
        export.EnsureSuccessStatusCode();
        var exported = Encoding.UTF8.GetString(await export.Content.ReadAsByteArrayAsync());
        Assert.Contains("DF-01,寸法外れ（外径）,Equipment,true", exported);
    }

    [Fact]
    public async Task CSV出力は数式とみなされる値に印を付け_取り込み直すと元の値に戻る()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        var result = await ImportAsync(client, "defect-reasons", """
            Code,Name,Category,IsActive
            DF-01,"=HYPERLINK(""http://example.invalid"",""x"")",Process,true
            DF-02,@SUM(A1),Process,true
            DF-03,-A1+1,Process,true
            DF-04,-5,Process,true
            DF-05,寸法外れ,Process,true
            """);
        Assert.Empty(result.Errors);

        // Excel等で開いたときに数式として実行されないよう ' を前に付ける。負の数・通常の文字列には付けない
        var exported = Encoding.UTF8.GetString(
            await (await client.GetAsync("/api/masters/csv/defect-reasons")).Content.ReadAsByteArrayAsync());
        Assert.Contains("DF-01,\"'=HYPERLINK(\"\"http://example.invalid\"\",\"\"x\"\")\",Process", exported);
        Assert.Contains("DF-02,'@SUM(A1),Process", exported);
        Assert.Contains("DF-03,'-A1+1,Process", exported);
        Assert.Contains("DF-04,-5,Process", exported);
        Assert.Contains("DF-05,寸法外れ,Process", exported);

        // 出力したCSVをそのまま取り込み直しても、印は外れて元の値のまま
        var again = await ImportAsync(client, "defect-reasons", exported.TrimStart('﻿'));
        Assert.Empty(again.Errors);
        var reasons = (await client.GetFromJsonAsync<List<DefectReasonResponse>>("/api/defect-reasons"))!;
        Assert.Equal("=HYPERLINK(\"http://example.invalid\",\"x\")", reasons.Single(r => r.Code == "DF-01").Name);
        Assert.Equal("@SUM(A1)", reasons.Single(r => r.Code == "DF-02").Name);
        Assert.Equal("-A1+1", reasons.Single(r => r.Code == "DF-03").Name);
    }

    [Fact]
    public async Task ユーザーCSVで最後のシステム管理者を降格できない()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);

        // 唯一の管理者を生産管理担当者へ降格する取込は失敗し、何も反映されない
        var demote = await ImportAsync(admin, "users", $"""
            UserName,DisplayName,Roles,IsActive
            {TestAuth.AdminUser},管理者,ProductionManager,true
            """);
        Assert.False(demote.Succeeded);
        Assert.Contains(demote.Errors, e => e.Message.Contains("システム管理者"));

        var unchanged = (await admin.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users"))!
            .Single(u => u.UserName == TestAuth.AdminUser);
        Assert.Contains(MesRoles.SystemAdmin, unchanged.Roles);

        // 同じ取込の中で別の管理者を立てるなら通る（行の順序に依存しない）
        var handover = await ImportAsync(admin, "users", $"""
            UserName,DisplayName,Roles,IsActive,InitialPassword
            {TestAuth.AdminUser},管理者,ProductionManager,true,
            admin2,管理者2,SystemAdmin,true,Passw0rd123
            """);
        Assert.True(handover.Succeeded, string.Join(" / ", handover.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task 作業区をCSVで一括登録でき上位が後の行でも解決される()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        // 上位（P1）を最後に書いても解決できる＝ファイル内の行順に依存しない
        var csv = """
            Code,Name,Level,ParentCode,IsActive
            WC01,溶接作業区,WorkCenter,A1,true
            A1,前工程エリア,Area,L1,true
            L1,組立1ライン,Line,P1,true
            P1,第一工場,Plant,,true
            """;
        var result = await ImportAsync(client, "work-centers", csv);
        Assert.True(result.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        Assert.Equal(4, result.Created);

        var items = await client.GetFromJsonAsync<List<WorkCenterResponse>>("/api/work-centers");
        Assert.Equal("A1", items!.Single(x => x.Code == "WC01").ParentCode);
        Assert.Null(items!.Single(x => x.Code == "P1").ParentId);

        // 出力は上の段から並ぶ
        var export = await client.GetAsync("/api/masters/csv/work-centers");
        var bytes = await export.Content.ReadAsByteArrayAsync();
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("Code,Name,Level,ParentCode,IsActive\r\nP1,第一工場,Plant,,true", text);
        Assert.Contains("WC01,溶接作業区,WorkCenter,A1,true", text);
    }

    [Fact]
    public async Task 作業区CSVは段の飛び越しと未登録の上位を行番号付きで拒否する()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        // 単票APIと同じ判定（WorkCenterHierarchyPolicy）が効く
        var skipped = await ImportAsync(client, "work-centers", """
            Code,Name,Level,ParentCode,IsActive
            P1,第一工場,Plant,,true
            WC01,溶接作業区,WorkCenter,P1,true
            """);
        Assert.False(skipped.Succeeded);
        Assert.Contains(skipped.Errors, e => e.Line == 3 && e.Message.Contains("エリア"));

        var missing = await ImportAsync(client, "work-centers", """
            Code,Name,Level,ParentCode,IsActive
            L1,組立1ライン,Line,P9,true
            """);
        Assert.False(missing.Succeeded);
        Assert.Contains(missing.Errors, e => e.Line == 2 && e.Message.Contains("P9"));

        // 1行でもエラーなら全件ロールバックされる
        var items = await client.GetFromJsonAsync<List<WorkCenterResponse>>("/api/work-centers");
        Assert.Empty(items!);
    }

    [Fact]
    public async Task 設備とロケーションのCSVで作業区をコード参照できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        Assert.True((await ImportAsync(client, "work-centers", """
            Code,Name,Level,ParentCode,IsActive
            P1,第一工場,Plant,,true
            L1,組立1ライン,Line,P1,true
            A1,前工程エリア,Area,L1,true
            WC01,溶接作業区,WorkCenter,A1,true
            """)).Succeeded);

        var equipments = await ImportAsync(client, "equipments", """
            AssetNo,Name,WorkCenterCode,Site,Status,MaintenanceType,MaintenanceThreshold,MaintenanceParts,IsActive
            EQ-01,プレス機,WC01,,Available,None,,,true
            """);
        Assert.True(equipments.Succeeded, string.Join(" / ", equipments.Errors.Select(e => e.Message)));
        var equipmentList = await client.GetFromJsonAsync<List<EquipmentResponse>>("/api/equipments");
        Assert.Equal("WC01", equipmentList!.Single().WorkCenterCode);

        // 設備に作業区以外の段を指定すると、単票APIと同じ理由で弾かれる
        var wrongLevel = await ImportAsync(client, "equipments", """
            AssetNo,Name,WorkCenterCode,Site,Status,MaintenanceType,MaintenanceThreshold,MaintenanceParts,IsActive
            EQ-02,旋盤,L1,,Available,None,,,true
            """);
        Assert.False(wrongLevel.Succeeded);
        Assert.Contains(wrongLevel.Errors, e => e.Line == 2 && e.Message.Contains("作業区を指定"));

        // 未登録の作業区コードは行番号付きで拒否
        var missing = await ImportAsync(client, "locations", """
            Code,WorkCenterCode,AreaType,ShelfNo,IsActive
            WH-01,WC99,MaterialWarehouse,A-1,true
            """);
        Assert.False(missing.Succeeded);
        Assert.Contains(missing.Errors, e => e.Line == 2 && e.Message.Contains("WC99"));

        // ロケーションは工場にも紐付けられる
        var locations = await ImportAsync(client, "locations", """
            Code,WorkCenterCode,AreaType,ShelfNo,IsActive
            WH-01,P1,MaterialWarehouse,A-1,true
            """);
        Assert.True(locations.Succeeded, string.Join(" / ", locations.Errors.Select(e => e.Message)));
        var locationList = await client.GetFromJsonAsync<List<LocationResponse>>("/api/locations");
        Assert.Equal("P1", locationList!.Single().WorkCenterCode);

        // 列を省くと現在の作業区が保たれる（列単位の部分更新）
        var kept = await ImportAsync(client, "locations", """
            Code,ShelfNo
            WH-01,B-2
            """);
        Assert.True(kept.Succeeded, string.Join(" / ", kept.Errors.Select(e => e.Message)));
        var afterKeep = await client.GetFromJsonAsync<List<LocationResponse>>("/api/locations");
        Assert.Equal("P1", afterKeep!.Single().WorkCenterCode);
        Assert.Equal("B-2", afterKeep!.Single().ShelfNo);

        // 列があって空欄なら紐付けを外す
        var cleared = await ImportAsync(client, "locations", """
            Code,WorkCenterCode
            WH-01,
            """);
        Assert.True(cleared.Succeeded, string.Join(" / ", cleared.Errors.Select(e => e.Message)));
        var afterClear = await client.GetFromJsonAsync<List<LocationResponse>>("/api/locations");
        Assert.Null(afterClear!.Single().WorkCenterId);
    }

    [Fact]
    public async Task 工順とユーザーのCSVで作業区をコード参照できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        Assert.True((await ImportAsync(client, "work-centers", """
            Code,Name,Level,ParentCode,IsActive
            P1,第一工場,Plant,,true
            L1,組立1ライン,Line,P1,true
            A1,前工程エリア,Area,L1,true
            WC01,溶接作業区,WorkCenter,A1,true
            """)).Succeeded);
        Assert.True((await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            FG-01,完成品,個,Product
            """)).Succeeded);
        Assert.True((await ImportAsync(client, "processes", """
            Code,Name,Category
            PR-01,組立,InHouse
            """)).Succeeded);

        var routing = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,StandardWorkMinutes,StandardSetupMinutes,WorkCenterCode
            FG-01,1,PR-01,30,10,WC01
            """);
        Assert.True(routing.Succeeded, string.Join(" / ", routing.Errors.Select(e => e.Message)));
        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        var steps = await client.GetFromJsonAsync<List<RoutingStepResponse>>(
            $"/api/products/{products!.Single().Id}/routing");
        Assert.Equal("WC01", steps!.Single().WorkCenterCode);

        // 工順の作業区は最下段のみ。上位の段は候補に入らないため未登録として弾かれる
        var wrongLevel = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,StandardWorkMinutes,StandardSetupMinutes,WorkCenterCode
            FG-01,1,PR-01,30,10,L1
            """);
        Assert.False(wrongLevel.Succeeded);
        Assert.Contains(wrongLevel.Errors, e => e.Line == 2 && e.Message.Contains("L1"));

        // ユーザーの作業場所は段を問わない
        var users = await ImportAsync(client, "users", """
            UserName,DisplayName,Roles,WorkCenterCode,IsActive,InitialPassword
            op1,作業者1,Operator,P1,true,Passw0rd!x
            """);
        Assert.True(users.Succeeded, string.Join(" / ", users.Errors.Select(e => e.Message)));
        var userList = await client.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users");
        Assert.Equal("P1", userList!.Single(u => u.UserName == "op1").WorkCenterCode);
    }

    [Fact]
    public async Task 工程管理項目をCSVで一括登録でき許容範囲の矛盾は行番号付きで拒否される()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(client, "processes", """
            Code,Name,Category
            PR-01,加熱,InHouse
            """)).Succeeded);

        var result = await ImportAsync(client, "control-items", """
            Code,Name,Unit,TargetValue,LowerLimit,UpperLimit,IsActive
            CI-01,加熱温度,℃,180,175,185,true
            """);
        Assert.True(result.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        var items = await client.GetFromJsonAsync<List<ControlItemResponse>>("/api/control-items");
        Assert.Equal(180m, items!.Single().TargetValue);

        // 単票APIと同じ条件で弾かれる
        var invalid = await ImportAsync(client, "control-items", """
            Code,Name,TargetValue,LowerLimit,UpperLimit
            CI-02,逆転,,200,100
            CI-03,範囲外,300,175,185
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 2 && e.Message.Contains("許容下限"));
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("指示値"));

        // 既存コードの更新で版数が上がる
        var revised = await ImportAsync(client, "control-items", """
            Code,Name,TargetValue,LowerLimit,UpperLimit
            CI-01,加熱温度,182,178,186
            """);
        Assert.True(revised.Succeeded, string.Join(" / ", revised.Errors.Select(e => e.Message)));
        Assert.Equal(1, revised.Updated);
        var after = await client.GetFromJsonAsync<List<ControlItemResponse>>("/api/control-items");
        Assert.Equal(2, after!.Single().Version);

        // 工順CSVで工程に紐付ける。未登録のコードはその行の誤り
        Assert.True((await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            FG-01,完成品,個,Product
            """)).Succeeded);
        var unknown = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,ControlItemCodes
            FG-01,1,PR-01,CI-01;CI-99
            """);
        Assert.False(unknown.Succeeded);
        Assert.Contains(unknown.Errors, e => e.Line == 2 && e.Message.Contains("CI-99"));
        var linked = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,ControlItemCodes
            FG-01,1,PR-01,CI-01
            """);
        Assert.True(linked.Succeeded, string.Join(" / ", linked.Errors.Select(e => e.Message)));
        var export = await (await client.GetAsync("/api/masters/csv/routing")).Content.ReadAsStringAsync();
        Assert.Contains("CI-01", export);

        // 紐付け中の項目はCSVからも無効化できない（単票APIと同じ条件）
        var deactivate = await ImportAsync(client, "control-items", """
            Code,Name,IsActive
            CI-01,加熱温度,false
            """);
        Assert.False(deactivate.Succeeded);
        Assert.Contains(deactivate.Errors, e => e.Message.Contains("FG-01"));
    }

    [Fact]
    public async Task 設備の保全部品をCSVで一括置換できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(client, "equipments", """
            AssetNo,Name,Status,MaintenanceType
            EQ-01,プレス機,Available,None
            """)).Succeeded);
        Assert.True((await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            PT-01,金型A,個,Material
            PT-02,Oリング,個,Material
            """)).Succeeded);

        var result = await ImportAsync(client, "equipment-parts", """
            EquipmentAssetNo,ProductCode,Category,QuantityPer,Note
            EQ-01,PT-01,資産管理部品,1,個体管理
            EQ-01,PT-02,消耗品,2,
            """);
        Assert.True(result.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        var equipments = await client.GetFromJsonAsync<List<EquipmentResponse>>("/api/equipments");
        var parts = await client.GetFromJsonAsync<List<EquipmentPartResponse>>(
            $"/api/equipments/{equipments!.Single().Id}/parts");
        Assert.Equal(2, parts!.Count);
        Assert.Equal(MaintenancePartCategory.Asset, parts[0].Category);

        // 未登録の設備は行番号付きで拒否
        var unknown = await ImportAsync(client, "equipment-parts", """
            EquipmentAssetNo,ProductCode,Category,QuantityPer
            EQ-99,PT-01,消耗品,1
            """);
        Assert.False(unknown.Succeeded);
        Assert.Contains(unknown.Errors, e => e.Message.Contains("EQ-99"));

        // 一括置換：CSVから外した行は消える
        var replaced = await ImportAsync(client, "equipment-parts", """
            EquipmentAssetNo,ProductCode,Category,QuantityPer
            EQ-01,PT-02,消耗品,5
            """);
        Assert.True(replaced.Succeeded, string.Join(" / ", replaced.Errors.Select(e => e.Message)));
        var after = await client.GetFromJsonAsync<List<EquipmentPartResponse>>(
            $"/api/equipments/{equipments!.Single().Id}/parts");
        Assert.Equal("PT-02", Assert.Single(after!).ProductCode);
        Assert.Equal(5m, after![0].QuantityPer);
    }

    [Fact]
    public async Task 保全手順書をCSVで登録し取り込み直すと版数が上がる()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(admin, "equipments", """
            AssetNo,Name,Status,MaintenanceType
            EQ-01,プレス機,Available,None
            """)).Succeeded);
        Assert.True((await ImportAsync(admin, "tools", """
            Code,Name,ToolType,Status
            T-01,金型A,型,使用可能
            """)).Succeeded);
        Assert.True((await ImportAsync(admin, "skills", """
            Code,Name,Type
            SK-MT,保全技能,Skill
            """)).Succeeded);

        const string csv = """
            ProcedureNo,Title,TargetEquipmentAssetNo,TargetToolCode,RequiredSkillCode,Steps,IsActive
            MP-01,プレス機点検,EQ-01,,SK-MT,"1. 油圧を確認する
            2. 異音を確認する",true
            MP-02,金型研磨,,T-01,,1. 研磨する,true
            """;
        var created = await ImportAsync(admin, "maintenance-procedures", csv);
        Assert.True(created.Succeeded, string.Join(" / ", created.Errors.Select(e => e.Message)));
        Assert.Equal(2, created.Created);
        var saved = (await admin.GetFromJsonAsync<List<MesApp.Core.Contracts.Maintenance.MaintenanceProcedureResponse>>(
            "/api/maintenance-procedures"))!;
        var press = saved.Single(p => p.ProcedureNo == "MP-01");
        Assert.Equal("プレス機", press.TargetEquipmentName);
        Assert.Equal("保全技能", press.RequiredSkillName);
        Assert.Contains("異音", press.Steps);
        Assert.Equal("金型A", saved.Single(p => p.ProcedureNo == "MP-02").TargetToolName);

        // 取り込み直しても件数は増えず、単票の更新と同じく版数が上がる
        var again = await ImportAsync(admin, "maintenance-procedures", csv);
        Assert.Equal((0, 2), (again.Created, again.Updated));
        saved = (await admin.GetFromJsonAsync<List<MesApp.Core.Contracts.Maintenance.MaintenanceProcedureResponse>>(
            "/api/maintenance-procedures"))!;
        Assert.Equal(2, saved.Count);
        Assert.All(saved, p => Assert.Equal(2, p.Version));

        // 出力は設備・治工具・スキルをコードで書き、そのまま取り込める
        var exported = await admin.GetStringAsync("/api/masters/csv/maintenance-procedures");
        Assert.Contains("MP-01,プレス機点検,EQ-01,,SK-MT,", exported);

        // 未登録の設備・手順の無い行は行番号付きで拒否し、正しい行も登録しない
        var invalid = await ImportAsync(admin, "maintenance-procedures", """
            ProcedureNo,Title,TargetEquipmentAssetNo,Steps
            MP-03,正しい行,EQ-01,1. 点検する
            MP-04,未登録の設備,EQ-99,1. 点検する
            MP-05,手順なし,EQ-01,
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("EQ-99"));
        Assert.Contains(invalid.Errors, e => e.Line == 4 && e.Message.Contains("Steps"));
        Assert.Equal(2, (await admin.GetFromJsonAsync<List<MesApp.Core.Contracts.Maintenance.MaintenanceProcedureResponse>>(
            "/api/maintenance-procedures"))!.Count);

        // 取込の権限は単票と同じ保全の権限（マスタ更新権限の生産管理担当者は取り込めない）
        using var maintenance = await TestAuth.CreateUserClientAsync(
            factory, admin, "mt1", "Passw0rd123", MesRoles.Maintenance);
        using var manager = await TestAuth.CreateUserClientAsync(
            factory, admin, "manager1", "Passw0rd123", MesRoles.ProductionManager);
        const string deactivate = "ProcedureNo,Title,Steps,IsActive\nMP-02,金型研磨,1. 研磨する,false\n";
        Assert.Equal(HttpStatusCode.Forbidden, (await PostCsvAsync(manager, "maintenance-procedures", deactivate)).StatusCode);
        Assert.True((await ImportAsync(maintenance, "maintenance-procedures", deactivate)).Succeeded);
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<MesApp.Core.Contracts.Maintenance.MaintenanceProcedureResponse>>(
            "/api/maintenance-procedures"))!, p => p.ProcedureNo == "MP-02");
    }

    [Fact]
    public async Task 作業手順書をCSVで登録し工順から番号で紐付けできる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var procedures = await ImportAsync(client, "work-procedures", """
            ProcedureNo,Title,Steps,Reference,IsActive
            SOP-01,組立作業手順,1. 部材を並べる,,true
            SOP-02,3Dデータの手順,,DOC-1234,true
            """);
        Assert.True(procedures.Succeeded, string.Join(" / ", procedures.Errors.Select(e => e.Message)));
        Assert.Equal(2, procedures.Created);

        // 手順も所在も無い行は行番号付きで拒否される
        var invalid = await ImportAsync(client, "work-procedures", """
            ProcedureNo,Title,Steps,Reference
            SOP-03,空の手順書,,
            """);
        Assert.False(invalid.Succeeded);
        Assert.Equal(2, invalid.Errors[0].Line);

        // 再取込は更新扱いで版数が上がる
        var revised = await ImportAsync(client, "work-procedures", """
            ProcedureNo,Title,Steps
            SOP-01,組立作業手順,1. 部材を並べる／2. 規定トルクで締結する
            """);
        Assert.True(revised.Succeeded, string.Join(" / ", revised.Errors.Select(e => e.Message)));
        Assert.Equal(1, revised.Updated);
        var saved = await client.GetFromJsonAsync<List<WorkProcedureResponse>>("/api/work-procedures");
        Assert.Equal(2, saved!.Single(p => p.ProcedureNo == "SOP-01").Version);
        Assert.Equal("DOC-1234", saved!.Single(p => p.ProcedureNo == "SOP-02").Reference);

        // 工順CSVから手順書番号で紐付ける
        Assert.True((await ImportAsync(client, "products", """
            Code,Name,Unit,Type
            FG-01,完成品,個,Product
            """)).Succeeded);
        Assert.True((await ImportAsync(client, "processes", """
            Code,Name,Category
            PR-01,組立,InHouse
            """)).Succeeded);
        var routing = await ImportAsync(client, "routing", """
            ProductCode,Sequence,ProcessCode,WorkProcedureNo
            FG-01,1,PR-01,SOP-01
            """);
        Assert.True(routing.Succeeded, string.Join(" / ", routing.Errors.Select(e => e.Message)));

        var products = await client.GetFromJsonAsync<List<ProductResponse>>("/api/products");
        var productId = products!.Single(p => p.Code == "FG-01").Id;
        var steps = await client.GetFromJsonAsync<List<RoutingStepResponse>>($"/api/products/{productId}/routing");
        Assert.Equal("SOP-01", Assert.Single(steps!).WorkProcedureNo);

        // 工順から参照中の手順書はCSVからも無効化できない（単票APIと同じ判定）
        var deactivate = await ImportAsync(client, "work-procedures", """
            ProcedureNo,Title,Steps,IsActive
            SOP-01,組立作業手順,1. 部材を並べる,false
            """);
        Assert.False(deactivate.Succeeded);
        Assert.Equal(2, deactivate.Errors[0].Line);
        Assert.Contains("FG-01", deactivate.Errors[0].Message, StringComparison.Ordinal);

        // 参照していない手順書は無効化できる
        Assert.True((await ImportAsync(client, "work-procedures", """
            ProcedureNo,Title,Reference,IsActive
            SOP-02,3Dデータの手順,DOC-1234,false
            """)).Succeeded);

        // 出力にも手順書番号が出る
        var export = await client.GetAsync("/api/masters/csv/routing");
        export.EnsureSuccessStatusCode();
        var exported = Encoding.UTF8.GetString(await export.Content.ReadAsByteArrayAsync());
        Assert.Contains("SOP-01", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 検査機をCSVで登録し校正期限を入出力できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var imported = await ImportAsync(client, "inspection-devices", """
            Code,Name,SerialNo,Location,CalibratedOn,CalibrationDueOn,CalibrationCycleDays,Note,IsActive
            MD-01,ノギス,SN-100,検査室,2026-01-10,2027-01-10,365,,true
            MD-02,三次元測定機,SN-200,検査室,2025-01-10,2026-01-10,365,期限切れ,true
            """);
        Assert.True(imported.Succeeded, string.Join(" / ", imported.Errors.Select(e => e.Message)));
        Assert.Equal(2, imported.Created);

        var devices = (await client.GetFromJsonAsync<List<InspectionDeviceResponse>>(
            "/api/inspection-devices"))!;
        Assert.False(devices.Single(d => d.Code == "MD-01").IsCalibrationExpired);
        // 2026-01-10 期限の機器は、業務日付（2026-09-16 以降のテスト実行時点）から見て期限切れ
        Assert.True(devices.Single(d => d.Code == "MD-02").IsCalibrationExpired);

        // 日付の書式違いは行番号付きで拒否される
        var badDate = await ImportAsync(client, "inspection-devices", """
            Code,Name,CalibrationDueOn
            MD-03,マイクロメータ,2026年1月10日
            """);
        Assert.False(badDate.Succeeded);
        Assert.Equal(2, badDate.Errors[0].Line);

        // 出力にも校正期限が出る
        var export = await client.GetAsync("/api/masters/csv/inspection-devices");
        export.EnsureSuccessStatusCode();
        var exported = Encoding.UTF8.GetString(await export.Content.ReadAsByteArrayAsync());
        Assert.Contains("2027-01-10", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 勤務シフトをCSVで登録し従業員の所属と直をCSVで設定できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var shifts = await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime,IsActive
            D,昼勤,06:00,18:00,true
            N,夜勤,18:00,06:00,true
            """);
        Assert.True(shifts.Succeeded, string.Join(" / ", shifts.Errors.Select(e => e.Message)));
        Assert.Equal(2, shifts.Created);
        // 境界（既定6時）にちょうど接する直は警告なし
        Assert.Empty(shifts.Warnings);
        var saved = await client.GetFromJsonAsync<List<ShiftResponse>>("/api/shifts");
        Assert.True(saved!.Single(s => s.Code == "N").CrossesMidnight);

        // 時間帯が重なる直は行番号付きで拒否される（単票APIと同じ条件）
        var overlapping = await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime
            E,準夜勤,16:00,00:00
            """);
        Assert.False(overlapping.Succeeded);
        Assert.Equal(2, overlapping.Errors[0].Line);

        // 時刻の書式違いも行番号付きで拒否される
        var badTime = await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime
            E,準夜勤,16時,00:00
            """);
        Assert.False(badTime.Succeeded);

        var users = await ImportAsync(client, "users", """
            UserName,DisplayName,Roles,Department,ShiftCode,IsActive,InitialPassword
            op1,作業者1,Operator,第1製造課,N,true,Passw0rd1
            """);
        Assert.True(users.Succeeded, string.Join(" / ", users.Errors.Select(e => e.Message)));
        var list = await client.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users");
        var op1 = list!.Single(u => u.UserName == "op1");
        Assert.Equal("第1製造課", op1.Department);
        Assert.Equal("N", op1.ShiftCode);

        // 所属者がいる直はCSVからも無効化できない（単票APIと同じ判定）
        var deactivate = await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime,IsActive
            N,夜勤,18:00,06:00,false
            """);
        Assert.False(deactivate.Succeeded);
        Assert.Equal(2, deactivate.Errors[0].Line);

        // 所属者がいない直は無効化できる
        Assert.True((await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime,IsActive
            D,昼勤,06:00,18:00,false
            """)).Succeeded);

        // 製造日の境界をまたぐ直は単票APIと同じく拒否しない。ただし警告は返す（Spec.md 5.7）。
        // 警告はエラーと違いロールバックしないので、取込そのものは成功する
        var crossing = await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime,IsActive
            N,夜勤,22:00,07:00,true
            """);
        Assert.True(crossing.Succeeded, string.Join(" / ", crossing.Errors.Select(e => e.Message)));
        var warning = Assert.Single(crossing.Warnings);
        Assert.Equal(2, warning.Line);
        Assert.Contains("製造日の境界時刻", warning.Message, StringComparison.Ordinal);
        Assert.Contains("'N'", warning.Message, StringComparison.Ordinal);
        // 実際に取り込まれている（警告で取り消されていない）
        var crossed = (await client.GetFromJsonAsync<List<ShiftResponse>>("/api/shifts"))!
            .Single(s => s.Code == "N");
        Assert.Equal(new TimeOnly(22, 0), crossed.StartTime);
        Assert.NotNull(crossed.BoundaryWarning);

        // 境界へ戻せば警告も消える
        var back = await ImportAsync(client, "shifts", """
            Code,Name,StartTime,EndTime,IsActive
            N,夜勤,18:00,06:00,true
            """);
        Assert.True(back.Succeeded);
        Assert.Empty(back.Warnings);

        // 列を書かなければ現状維持（作業場所と同じ扱い）
        Assert.True((await ImportAsync(client, "users", """
            UserName,DisplayName
            op1,作業者1（改称）
            """)).Succeeded);
        var kept = (await client.GetFromJsonAsync<List<UserSummaryResponse>>("/api/users"))!
            .Single(u => u.UserName == "op1");
        Assert.Equal("第1製造課", kept.Department);
        Assert.Equal("N", kept.ShiftCode);

        // 出力にも所属と直が出る
        var export = await client.GetAsync("/api/masters/csv/users");
        export.EnsureSuccessStatusCode();
        var exported = Encoding.UTF8.GetString(await export.Content.ReadAsByteArrayAsync());
        Assert.Contains("第1製造課", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 治工具CSVでも使用中を手で付け外しできない()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        var ctx = await Phase3TestData.SetupAsync(client);

        var created = await ImportAsync(client, "tools", """
            Code,Name,ToolType,Status
            T-01,金型A,型,使用可能
            T-02,金型B,型,使用可能
            """);
        Assert.True(created.Succeeded, string.Join(" / ", created.Errors.Select(e => e.Message)));
        var tools = await client.GetFromJsonAsync<List<ToolResponse>>("/api/tools");
        var t01 = tools!.Single(t => t.Code == "T-01");

        var order = await Phase3TestData.CreateReleasedOrderAsync(client, ctx.ProductId, 10m);
        (await client.PostAsJsonAsync("/api/tool-issues",
            new MesApp.Core.Contracts.Maintenance.ToolAllocateRequest(t01.Id, order.WorkOrders[0].Id, null)))
            .EnsureSuccessStatusCode();

        // 引当中の T-01 を使用可能に戻す行、引当の無い T-02 と新規 T-03 を使用中にする行はエラー
        var rejected = await ImportAsync(client, "tools", """
            Code,Name,ToolType,Status
            T-01,金型A,型,使用可能
            T-02,金型B,型,使用中
            T-03,金型C,型,使用中
            """);
        Assert.False(rejected.Succeeded);
        Assert.Contains(rejected.Errors, e => e.Line == 2 && e.Message.Contains("引当中"));
        Assert.Contains(rejected.Errors, e => e.Line == 3 && e.Message.Contains("引当で設定"));
        Assert.Contains(rejected.Errors, e => e.Line == 4 && e.Message.Contains("引当で設定"));

        // Status 列を省いた取込は現在の状態（使用中）を保つので通る
        var kept = await ImportAsync(client, "tools", """
            Code,Name,ToolType
            T-01,金型A（改）,型
            """);
        Assert.True(kept.Succeeded, string.Join(" / ", kept.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task 生産計画はキーで上書きし作業区なしも1つのキーとして扱う()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(admin, "processes", "Code,Name\nPR-01,組立\nPR-02,検査\n")).Succeeded);
        Assert.True((await ImportAsync(admin, "products", "Code,Name,Unit\nFG-1,製品1,個\n")).Succeeded);
        Assert.True((await ImportAsync(admin, "work-centers", "Code,Name,Level\nPL,工場,Plant\n")).Succeeded);

        var first = await ImportAsync(admin, "production-plans", """
            BusinessDate,ProductCode,ProcessCode,WorkCenterCode,PlannedQuantity,Note
            2026-10-01,FG-1,PR-01,,100,
            2026-10-02,FG-1,PR-01,PL,50,工場分
            2026-10-02,FG-1,PR-02,,0,休止
            """);
        Assert.True(first.Succeeded, string.Join(" / ", first.Errors.Select(e => e.Message)));
        Assert.Equal(3, first.Created);

        // 作業区が空欄の行は、同じ製造日・品目・工程の作業区なしの計画を上書きする（二重に追加しない）
        var revised = await ImportAsync(admin, "production-plans", """
            BusinessDate,ProductCode,ProcessCode,WorkCenterCode,PlannedQuantity
            2026-10-01,FG-1,PR-01,,120
            2026-10-03,FG-1,PR-01,,10
            """);
        Assert.True(revised.Succeeded, string.Join(" / ", revised.Errors.Select(e => e.Message)));
        Assert.Equal((1, 1), (revised.Created, revised.Updated));
        var plans = (await admin.GetFromJsonAsync<List<ProductionPlanResponse>>("/api/production-plans"))!;
        Assert.Equal(4, plans.Count);
        Assert.Equal(120m, plans.Single(p => p.BusinessDate == new DateOnly(2026, 10, 1) && p.WorkCenterId is null).PlannedQuantity);
        Assert.Equal(50m, plans.Single(p => p.WorkCenterCode == "PL").PlannedQuantity);
        // Note 列が無いファイルでは備考を保つ
        Assert.Equal("休止", plans.Single(p => p.ProcessCode == "PR-02").Note);

        // CSVで入れた作業区なしの計画は、単票APIでも同じキーとして重複になる（判定が共通）
        var nullKey = plans.Single(p => p.BusinessDate == new DateOnly(2026, 10, 3));
        var conflict = await admin.PostAsJsonAsync("/api/production-plans", new ProductionPlanRequest(
            nullKey.BusinessDate, nullKey.ProductId, nullKey.ProcessId, null, 5m, null));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // 存在しないコード・負の数量・ファイル内のキー重複、作業区なしと作業区ありの混在（既存との間・ファイル内とも）は
        // エラーで、正しい行も含めて全体を取り消す
        var invalid = await ImportAsync(admin, "production-plans", """
            BusinessDate,ProductCode,ProcessCode,WorkCenterCode,PlannedQuantity
            2026-10-04,FG-1,PR-01,,10
            2026-10-05,FG-X,PR-01,,10
            2026-10-05,FG-1,PR-01,WC-X,10
            2026-10-05,FG-1,PR-01,,-1
            2026-10-06,FG-1,PR-01,,5
            2026-10-06,FG-1,PR-01,,6
            2026-10-01,FG-1,PR-01,PL,10
            2026-10-07,FG-1,PR-01,,1
            2026-10-07,FG-1,PR-01,PL,1
            """);
        Assert.False(invalid.Succeeded);
        Assert.Equal([3, 4, 5, 7, 8, 9, 10], invalid.Errors.Select(e => e.Line).Order());
        Assert.Equal(4, (await admin.GetFromJsonAsync<List<ProductionPlanResponse>>("/api/production-plans"))!.Count);

        // 画面の出力（api/production-plans/csv）は一覧と同じ条件で絞れる。列は取込と同じ
        var oneDay = await admin.GetStringAsync("/api/production-plans/csv?from=2026-10-02&to=2026-10-02");
        Assert.Equal(3, oneDay.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        var underPlant = await admin.GetStringAsync(
            $"/api/production-plans/csv?workCenterId={plans.Single(p => p.WorkCenterCode == "PL").WorkCenterId}");
        Assert.Equal(2, underPlant.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.GetAsync("/api/production-plans/csv?from=2026-10-02&to=2026-10-01")).StatusCode);

        // 出力したCSVをそのまま取り込み直しても差分が出ない
        var exported = await admin.GetStringAsync("/api/production-plans/csv");
        Assert.Equal(exported, await admin.GetStringAsync("/api/masters/csv/production-plans"));
        var roundTrip = await ImportAsync(admin, "production-plans", exported);
        Assert.True(roundTrip.Succeeded, string.Join(" / ", roundTrip.Errors.Select(e => e.Message)));
        Assert.Equal((0, 4), (roundTrip.Created, roundTrip.Updated));
        Assert.Equal(exported, await admin.GetStringAsync("/api/production-plans/csv"));
        var after = (await admin.GetFromJsonAsync<List<ProductionPlanResponse>>("/api/production-plans"))!;
        Assert.Equal(plans.Select(p => p.UpdatedAt), after.Select(p => p.UpdatedAt));

        // 取込の権限は単票の登録と同じ（ProductionManage）。作業者は出力できるが取り込めない
        using var operator_ = await TestAuth.CreateUserClientAsync(factory, admin, "op1", "Passw0rd123", MesRoles.Operator);
        Assert.Equal(HttpStatusCode.OK, (await operator_.GetAsync("/api/production-plans/csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostCsvAsync(operator_, "production-plans", exported)).StatusCode);
        var kind = (await admin.GetFromJsonAsync<List<CsvKindInfo>>("/api/masters/csv/kinds"))!
            .Single(k => k.Kind == "production-plans");
        Assert.Equal(MesRoleGroups.ProductionManage, kind.WriteRoles);
    }

    // ---- CSVの列の約束（Spec.md 3.8。docs-dev/IntegrationApiTasks.md INT-02） ----

    /// <summary>基準ファイルを書き直すときに立てる環境変数（列を足したとき。互換を壊す変更はこれでは通らない）</summary>
    private const string UpdateContractVariable = "MESAPP_UPDATE_CSV_CONTRACT";

    private sealed record ContractColumn(string Name, bool Required, List<string> Aliases);

    private sealed record ContractKind(string Area, string Kind, List<ContractColumn> Columns);

    private sealed record CsvContract(int Version, List<ContractKind> Kinds);

    private static readonly System.Text.Json.JsonSerializerOptions ContractJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
    };

    /// <summary>基準ファイルの場所（ソースの横。テストから書き直せるよう出力先ではなくソースを指す）</summary>
    private static string ContractPath([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "CsvContract.v1.json");

    /// <summary>今の列定義（マスタCSV・実績CSVの全種別）</summary>
    private static CsvContract CurrentContract() => new(1,
    [
        .. MesApp.Api.Services.MasterCsvKinds.All.Select(k => ToContract("master", k)),
        .. MesApp.Api.Services.ActualCsvKinds.All.Select(k => ToContract("actual", k.Info)),
    ]);

    private static ContractKind ToContract(string area, CsvKindInfo kind) =>
        new(area, kind.Kind, [.. kind.Columns.Select(c => new ContractColumn(c.Name, c.Required, [.. c.Aliases]))]);

    /// <summary>
    /// 基準から今へ、外部の連携を壊す変更を挙げる。種別・列を消す／名前を変える（以前の名前を別名に残さずに）／
    /// 任意を必須にする／新しい列を必須で足す、を壊す変更とする。列の追加（任意）と、必須→任意は壊さない
    /// </summary>
    private static List<string> BreakingChanges(CsvContract baseline, CsvContract current)
    {
        var problems = new List<string>();
        foreach (var before in baseline.Kinds)
        {
            var after = current.Kinds.SingleOrDefault(k => k.Area == before.Area && k.Kind == before.Kind);
            if (after is null)
            {
                problems.Add($"{before.Area}/{before.Kind}：種別が無くなった");
                continue;
            }
            foreach (var column in before.Columns)
            {
                var now = after.Columns.SingleOrDefault(c => c.Name == column.Name)
                    ?? after.Columns.SingleOrDefault(c => c.Aliases.Contains(column.Name));
                if (now is null)
                {
                    problems.Add($"{before.Kind}.{column.Name}：列が無くなった（名前を変えたなら以前の名前を Aliases に残す）");
                }
                else if (now.Required && !column.Required)
                {
                    problems.Add($"{before.Kind}.{column.Name}：任意だった列が必須になった");
                }
            }
            foreach (var added in after.Columns.Where(c =>
                         !before.Columns.Any(b => b.Name == c.Name || c.Aliases.Contains(b.Name))))
            {
                if (added.Required)
                {
                    problems.Add($"{before.Kind}.{added.Name}：必須の列を足した（省けば今までどおりに動く任意の列で足す）");
                }
            }
        }
        return problems;
    }

    [Fact]
    public void CSVの列の約束_基準ファイルから外部の連携を壊す変更をしていない()
    {
        var baseline = System.Text.Json.JsonSerializer.Deserialize<CsvContract>(File.ReadAllText(ContractPath()), ContractJson)!;
        var problems = BreakingChanges(baseline, CurrentContract());
        Assert.True(problems.Count == 0,
            "CSVの列は連携API・フォルダ連携の約束です（Spec.md 3.8）。次の変更は外部の連携を壊します：\n" + string.Join("\n", problems));
    }

    [Fact]
    public void CSVの列の約束_基準ファイルが今の列定義と同じ()
    {
        var current = System.Text.Json.JsonSerializer.Serialize(CurrentContract(), ContractJson).ReplaceLineEndings("\n") + "\n";
        if (Environment.GetEnvironmentVariable(UpdateContractVariable) == "1")
        {
            File.WriteAllText(ContractPath(), current);
        }
        var saved = File.Exists(ContractPath()) ? File.ReadAllText(ContractPath()).ReplaceLineEndings("\n") : "";
        Assert.True(saved == current,
            $"CSVの列定義が基準ファイル（{Path.GetFileName(ContractPath())}）と違います。列を足しただけなら、" +
            $"$env:{UpdateContractVariable}='1' を立ててこのテストを流すと基準ファイルが更新されます。更新した基準ファイルは同じコミットに入れてください。");
    }

    [Fact]
    public void CSVの列の約束_削除_改名_必須化を見つけ_任意の列の追加と別名つきの改名は通す()
    {
        var baseline = CurrentContract();
        var products = baseline.Kinds.Single(k => k.Kind == "products");
        CsvContract With(Func<ContractKind, ContractKind> change) =>
            baseline with { Kinds = [.. baseline.Kinds.Select(k => k.Kind == "products" ? change(k) : k)] };

        var optional = products.Columns.First(c => !c.Required);
        // 消す・別名なしで改名する・任意を必須にする・必須の列を足すのは壊す変更
        Assert.NotEmpty(BreakingChanges(baseline, With(k => k with { Columns = [.. k.Columns.Where(c => c != optional)] })));
        Assert.NotEmpty(BreakingChanges(baseline, With(k => k with
        {
            Columns = [.. k.Columns.Select(c => c == optional ? c with { Name = "Renamed" } : c)],
        })));
        Assert.NotEmpty(BreakingChanges(baseline, With(k => k with
        {
            Columns = [.. k.Columns.Select(c => c == optional ? c with { Required = true } : c)],
        })));
        Assert.NotEmpty(BreakingChanges(baseline, With(k => k with { Columns = [.. k.Columns, new("NewRequired", true, [])] })));
        Assert.NotEmpty(BreakingChanges(baseline, baseline with { Kinds = [.. baseline.Kinds.Where(k => k.Kind != "products")] }));

        // 任意の列を足す・必須を任意にする・以前の名前を別名に残して改名するのは壊さない
        Assert.Empty(BreakingChanges(baseline, With(k => k with { Columns = [.. k.Columns, new("NewOptional", false, [])] })));
        Assert.Empty(BreakingChanges(baseline, With(k => k with
        {
            Columns = [.. k.Columns.Select(c => c.Required ? c with { Required = false } : c)],
        })));
        Assert.Empty(BreakingChanges(baseline, With(k => k with
        {
            Columns = [.. k.Columns.Select(c => c == optional ? c with { Name = "Renamed", Aliases = [optional.Name] } : c)],
        })));
    }

    [Fact]
    public void CSVの以前の列名で書いた列も同じ列として読み_新旧両方あればエラーにする()
    {
        var kind = new CsvKindInfo("test", "テスト", false,
        [
            new CsvColumnInfo("Code", "コード", true, null) { Aliases = ["OldCode"] },
            new CsvColumnInfo("Name", "名称", false, null),
        ]);

        var errors = new List<CsvImportError>();
        var table = MesApp.Api.Services.CsvImport.Prepare(kind, "OldCode,Name\nA-1,名前\n", errors);
        Assert.Empty(errors);
        Assert.Equal("A-1", table!.Value(table.Rows[0], "Code"));

        var both = MesApp.Api.Services.CsvImport.Prepare(kind, "Code,OldCode,Name\nA-1,A-2,名前\n", errors);
        Assert.Null(both);
        Assert.Contains(errors, e => e.Message.Contains("OldCode"));
    }

    // ---- 連携API の CSV（Spec.md 3.8 連携API。INT-02） ----

    private const string EquipmentCsv = "AssetNo,Name\nEQ-01,マシニングセンタ\n";
    private const string EquipmentLogCsv = "EquipmentAssetNo,Status,StartedAt,EndedAt\nEQ-01,Running,2026-09-01 08:00,2026-09-01 12:00\n";

    private static Task<HttpResponseMessage> PostIntegrationCsvAsync(
        HttpClient client, string path, string csv, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/integration/v1/{path}")
        {
            Content = new StringContent(csv, Encoding.UTF8, "text/csv"),
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }
        return client.SendAsync(request);
    }

    private static async Task<int> EquipmentLogCountAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MesAppDbContext>().EquipmentLogs.CountAsync();
    }

    [Fact]
    public async Task 連携APIでAPIキーを使ってマスタ_実績_ZIPを取り込み_失敗は422で返す()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (_, created) = await TestAuth.IssueApiKeyAsync(factory, admin, "erp-link", MesRoles.ProductionManager);
        using var client = TestAuth.CreateApiKeyClient(factory, created.PlainKey);

        // 種別と列定義（画面のマスタCSV・実績CSVと同じ）
        var kinds = await client.GetFromJsonAsync<IntegrationCsvKindsResponse>("/api/integration/v1/csv-kinds");
        Assert.Contains(kinds!.Masters, k => k.Kind == "equipments" && k.WriteRoles == MesRoleGroups.MasterWrite);
        Assert.Contains(kinds.Actuals, k => k.Kind == "equipment-logs");

        // マスタ・実績の取込。検証のみは反映しない
        var master = await PostIntegrationCsvAsync(client, "masters/equipments", EquipmentCsv);
        Assert.Equal(HttpStatusCode.OK, master.StatusCode);
        Assert.Equal(1, (await master.Content.ReadFromJsonAsync<CsvImportResult>())!.Created);
        Assert.Equal(HttpStatusCode.OK, (await PostIntegrationCsvAsync(client, "actuals/equipment-logs?dryRun=true", EquipmentLogCsv)).StatusCode);
        Assert.Equal(0, await EquipmentLogCountAsync(factory));
        Assert.Equal(HttpStatusCode.OK, (await PostIntegrationCsvAsync(client, "actuals/equipment-logs", EquipmentLogCsv)).StatusCode);
        Assert.Equal(1, await EquipmentLogCountAsync(factory));

        // 取込のエラーは 422 で、本文は行ごとのエラー付きの取込結果
        var failed = await PostIntegrationCsvAsync(client, "actuals/equipment-logs", "EquipmentAssetNo,Status,StartedAt\nNO-SUCH,Running,2026-09-01 08:00\n");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        var failedResult = (await failed.Content.ReadFromJsonAsync<CsvImportResult>())!;
        Assert.False(failedResult.Succeeded);
        Assert.Contains(failedResult.Errors, e => e.Line == 2);

        // ZIP（マスタ）。中に実績が混ざっていれば 400
        var zip = MesApp.Api.Services.CsvBundle.ToZip([("01_defect-reasons.csv", DefectReasonCsv)]);
        var bundle = await client.PostAsync("/api/integration/v1/masters/bundle", new ByteArrayContent(zip));
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        Assert.True((await bundle.Content.ReadFromJsonAsync<CsvBundleImportResult>())!.Succeeded);
        var mixed = MesApp.Api.Services.CsvBundle.ToZip([("01_defect-reasons.csv", DefectReasonCsv), ("02_equipment-logs.csv", EquipmentLogCsv)]);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/integration/v1/masters/bundle", new ByteArrayContent(mixed))).StatusCode);

        // マスタの出力（画面の出力と同じ内容）
        var export = await client.GetAsync("/api/integration/v1/masters/equipments");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Contains("EQ-01", await export.Content.ReadAsStringAsync());

        // 種別が無ければ 404
        Assert.Equal(HttpStatusCode.NotFound, (await PostIntegrationCsvAsync(client, "masters/no-such-kind", EquipmentCsv)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostIntegrationCsvAsync(client, "actuals/equipments", EquipmentCsv)).StatusCode);
    }

    [Fact]
    public async Task 連携APIのCSV取込はキーの利用者のロールで判定する()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (_, created) = await TestAuth.IssueApiKeyAsync(factory, admin, "line-pc", MesRoles.Operator);
        using var client = TestAuth.CreateApiKeyClient(factory, created.PlainKey);

        // 作業者はマスタを取り込めない（画面と同じ）。設備稼働記録は誰でも取り込める（単票APIと同じ）
        Assert.Equal(HttpStatusCode.Forbidden, (await PostIntegrationCsvAsync(client, "masters/equipments", EquipmentCsv)).StatusCode);
        (await PostCsvAsync(admin, "equipments", EquipmentCsv)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await PostIntegrationCsvAsync(client, "actuals/equipment-logs", EquipmentLogCsv)).StatusCode);
        var zip = MesApp.Api.Services.CsvBundle.ToZip([("01_defect-reasons.csv", DefectReasonCsv)]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/integration/v1/masters/bundle", new ByteArrayContent(zip))).StatusCode);

        // キーが無ければ 401
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostIntegrationCsvAsync(anonymous, "actuals/equipment-logs", EquipmentLogCsv)).StatusCode);
    }

    [Fact]
    public async Task 連携APIは同じIdempotency_Keyの送り直しで二重に取り込まず_中身が違えば409()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var (_, created) = await TestAuth.IssueApiKeyAsync(factory, admin, "erp-link", MesRoles.ProductionManager);
        using var client = TestAuth.CreateApiKeyClient(factory, created.PlainKey);
        (await PostIntegrationCsvAsync(client, "masters/equipments", EquipmentCsv)).EnsureSuccessStatusCode();

        var first = await PostIntegrationCsvAsync(client, "actuals/equipment-logs", EquipmentLogCsv, "order-20260901-001");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var again = await PostIntegrationCsvAsync(client, "actuals/equipment-logs", EquipmentLogCsv, "order-20260901-001");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.True(again.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1, (await again.Content.ReadFromJsonAsync<CsvImportResult>())!.Created);
        Assert.Equal(1, await EquipmentLogCountAsync(factory));

        // 同じキーで中身が違えば 409（取り込まない）
        var other = EquipmentLogCsv.Replace("12:00", "13:00");
        Assert.Equal(HttpStatusCode.Conflict,
            (await PostIntegrationCsvAsync(client, "actuals/equipment-logs", other, "order-20260901-001")).StatusCode);
        Assert.Equal(1, await EquipmentLogCountAsync(factory));

        // 失敗の応答も覚えていて、送り直しても同じ 422（取り込まない）
        const string bad = "EquipmentAssetNo,Status,StartedAt\nNO-SUCH,Running,2026-09-01 08:00\n";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostIntegrationCsvAsync(client, "actuals/equipment-logs", bad, "bad-1")).StatusCode);
        var badAgain = await PostIntegrationCsvAsync(client, "actuals/equipment-logs", bad, "bad-1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badAgain.StatusCode);
        Assert.True(badAgain.Headers.Contains("Idempotent-Replayed"));

        // キーは呼び出し元ごと。別のキーの利用者が同じ値を使っても、別の要求として取り込む
        var (_, second) = await TestAuth.IssueApiKeyAsync(factory, admin, "erp-link2", MesRoles.ProductionManager);
        using var secondClient = TestAuth.CreateApiKeyClient(factory, second.PlainKey);
        Assert.Equal(HttpStatusCode.OK,
            (await PostIntegrationCsvAsync(secondClient, "actuals/equipment-logs", EquipmentLogCsv, "order-20260901-001")).StatusCode);
        Assert.Equal(2, await EquipmentLogCountAsync(factory));

        // キーを付けなければ、送るたびに取り込む（実績CSVは常に新規登録）
        (await PostIntegrationCsvAsync(client, "actuals/equipment-logs", EquipmentLogCsv)).EnsureSuccessStatusCode();
        Assert.Equal(3, await EquipmentLogCountAsync(factory));

        // 24時間を過ぎた記録は消え、同じキーでも新しい要求として扱う
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MesAppDbContext>();
            await db.IntegrationRequests.ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAtUnixSeconds, 0L));
        }
        Assert.Equal(HttpStatusCode.OK,
            (await PostIntegrationCsvAsync(client, "actuals/equipment-logs", EquipmentLogCsv, "order-20260901-001")).StatusCode);
        Assert.Equal(4, await EquipmentLogCountAsync(factory));
    }

    // ---- フォルダ連携（Spec.md 3.8 フォルダ連携） ----

    /// <summary>連携フォルダを一時ディレクトリに向けた ApiFactory。常駐処理の間隔は長くし、走査はテストから呼ぶ</summary>
    private static (ApiFactory Factory, string Root) CreateFolderLinkFactory(string userName = TestAuth.AdminUser)
    {
        var root = Directory.CreateTempSubdirectory("mesapp-folder-link-").FullName;
        var factory = new ApiFactory(new Dictionary<string, string>
        {
            ["FolderLink:Root"] = root,
            ["FolderLink:UserName"] = userName,
            ["FolderLink:PollSeconds"] = "3600",
            ["FolderLink:SettleSeconds"] = "0",
        });
        return (factory, root);
    }

    private static async Task<FolderLinkStatusResponse> ScanAsync(HttpClient client)
    {
        var response = await client.PostAsync("/api/folder-link/scan", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<FolderLinkStatusResponse>())!;
    }

    private static string[] FilesUnder(string root, string folder, string pattern) =>
        Directory.Exists(Path.Combine(root, folder))
            ? Directory.GetFiles(Path.Combine(root, folder), pattern, SearchOption.AllDirectories)
            : [];

    private const string DefectReasonCsv = "Code,Name,Category,IsActive\nDF-01,寸法外れ,Process,true\n";

    [Fact]
    public async Task フォルダ連携でinboxのCSVを取り込み_結果に応じてprocessedとerrorへ移す()
    {
        var (factory, root) = CreateFolderLinkFactory();
        using var _ = factory;
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(Path.Combine(inbox, "defect-reasons"));

        // 直下はファイル名で、種別フォルダの中は名前に関係なくフォルダ名で種別を決める
        await File.WriteAllTextAsync(Path.Combine(inbox, "defect-reasons.csv"), DefectReasonCsv);
        await File.WriteAllTextAsync(Path.Combine(inbox, "defect-reasons", "ERP出力.csv"),
            "Code,Name,Category,IsActive\nDF-02,キズ,Process,true\n");
        // 1行でもエラーなら何も反映しない（画面からの取込と同じ）
        await File.WriteAllTextAsync(Path.Combine(inbox, "02_defect-reasons.csv"),
            "Code,Name,Category,IsActive\nDF-03,打痕,Process,true\nDF-04,欠け,存在しない区分,true\n");
        await File.WriteAllTextAsync(Path.Combine(inbox, "unknown-kind.csv"), "A,B\n1,2\n");
        // CSV・ZIP 以外は触らない（書き出し途中の一時ファイルなど）
        await File.WriteAllTextAsync(Path.Combine(inbox, "writing.tmp"), "x");

        var status = await ScanAsync(client);
        Assert.True(status.Enabled);
        Assert.Null(status.ConfigError);
        Assert.Equal(4, status.Recent.Count);
        Assert.Equal(2, status.Recent.Count(r => r.Succeeded));
        Assert.Contains(status.Recent, r => r.FileName == "defect-reasons/ERP出力.csv" && r.Succeeded && r.Created == 1);
        Assert.Contains(status.Recent, r => r.FileName == "02_defect-reasons.csv" && !r.Succeeded && r.Messages.Count > 0);

        var reasons = (await client.GetFromJsonAsync<List<DefectReasonResponse>>("/api/defect-reasons"))!;
        Assert.Equal(["DF-01", "DF-02"], reasons.Select(r => r.Code).Order());

        // 取り込んだものも取り込めなかったものも inbox から無くなり、横に結果ファイルが付く。CSV 以外は残る
        Assert.Equal(["writing.tmp"], Directory.GetFiles(inbox, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.Equal(2, FilesUnder(root, "processed", "*.csv").Length);
        Assert.Equal(2, FilesUnder(root, "error", "*.csv").Length);
        Assert.Equal(4, FilesUnder(root, "processed", "*.result.txt").Length + FilesUnder(root, "error", "*.result.txt").Length);
        // 種別フォルダの中のファイルは、移した先でも種別フォルダに入れる（直してそのまま戻せる）
        Assert.Single(FilesUnder(root, "processed", "ERP出力.csv"),
            f => Path.GetFileName(Path.GetDirectoryName(f)) == "defect-reasons");

        // 取込は設定した利用者として監査ログに残る
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MesAppDbContext>();
        var logs = await db.AuditLogs.AsNoTracking()
            .Where(l => l.Category == "Master" && l.Action == "CsvImport").ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, l => Assert.Equal(TestAuth.AdminUser, l.UserName));
    }

    [Fact]
    public async Task フォルダ連携は取込の利用者の権限で判定する()
    {
        var (factory, root) = CreateFolderLinkFactory("folder-op");
        using var _ = factory;
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        using var op = await TestAuth.CreateUserClientAsync(factory, admin, "folder-op", "Passw0rd123", MesRoles.Operator);
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "defect-reasons.csv"), DefectReasonCsv);

        var status = await ScanAsync(admin);
        var result = Assert.Single(status.Recent);
        Assert.False(result.Succeeded);
        Assert.Empty((await admin.GetFromJsonAsync<List<DefectReasonResponse>>("/api/defect-reasons"))!);
        Assert.Single(FilesUnder(root, "error", "defect-reasons.csv"));
    }

    [Fact]
    public async Task フォルダ連携は利用者がいなければ取り込まず_ファイルをinboxに残す()
    {
        var (factory, root) = CreateFolderLinkFactory("no-such-user");
        using var _ = factory;
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "defect-reasons.csv"), DefectReasonCsv);

        var status = await ScanAsync(admin);
        Assert.NotNull(status.ConfigError);
        Assert.Empty(status.Recent);
        Assert.True(File.Exists(Path.Combine(inbox, "defect-reasons.csv")));
    }

    [Fact]
    public async Task フォルダ連携が未設定なら走査できず_状態の参照はシステム管理者だけ()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        var status = await admin.GetFromJsonAsync<FolderLinkStatusResponse>("/api/folder-link/status");
        Assert.False(status!.Enabled);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/folder-link/scan", null)).StatusCode);

        using var manager = await TestAuth.CreateUserClientAsync(
            factory, admin, "manager", "Passw0rd123", MesRoles.ProductionManager);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync("/api/folder-link/status")).StatusCode);
    }

    [Fact]
    public async Task 設備CSVで設備イベントの収集を切り替えられ実績CSVの記録元が残る()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        // 列を省いた設備CSVは今までどおり（収集しない）
        Assert.True((await ImportAsync(client, "equipments", "AssetNo,Name\nEQ-01,プレス機\nEQ-02,検査機\n")).Succeeded);
        Assert.True((await ImportActualAsync(client, "equipment-logs", EquipmentLogCsv)).Succeeded);

        // 列で立てると、その設備の実績CSVの稼働記録は拒否される
        Assert.True((await ImportAsync(client, "equipments", "AssetNo,Name,CollectsEvents\nEQ-01,プレス機,true\n")).Succeeded);
        var rejected = await ImportActualAsync(client, "equipment-logs", EquipmentLogCsv);
        Assert.False(rejected.Succeeded);
        Assert.Contains(rejected.Errors, e => e.Message.Contains("EQ-01"));

        // 列を省いて取り込み直しても、立てたフラグは保たれる
        Assert.True((await ImportAsync(client, "equipments", "AssetNo,Name\nEQ-01,プレス機改\n")).Succeeded);
        var equipments = await client.GetFromJsonAsync<List<EquipmentResponse>>("/api/equipments");
        Assert.True(equipments!.Single(e => e.AssetNo == "EQ-01").CollectsEvents);
        Assert.False(equipments!.Single(e => e.AssetNo == "EQ-02").CollectsEvents);

        var logs = await client.GetFromJsonAsync<PagedResult<EquipmentLogResponse>>("/api/equipment-logs");
        Assert.Equal(EquipmentLogSource.Csv, Assert.Single(logs!.Items).Source);

        // 出力に列が出る
        var exported = await client.GetStringAsync("/api/masters/csv/equipments");
        Assert.Contains("CollectsEvents", exported.Split('\n')[0]);
    }

    [Fact]
    public async Task 停止原因の対応表をCSVで入出力でき共通の行の重複を拒否する()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        Assert.True((await ImportAsync(client, "equipments", "AssetNo,Name\nEQ-01,プレス機\n")).Succeeded);

        var imported = await ImportAsync(client, "equipment-alarm-codes",
            "EquipmentAssetNo,AlarmCode,StopCause\n,A-101,材料切れ\nEQ-01,A-101,金型の温度異常\n");
        Assert.True(imported.Succeeded);
        Assert.Equal(2, imported.Created);

        // 同じキーは更新。共通の行もキー（資産番号が空＋アラーム番号）で突き合わせる
        var updated = await ImportAsync(client, "equipment-alarm-codes",
            "EquipmentAssetNo,AlarmCode,StopCause\n,A-101,材料切れ（補充待ち）\n");
        Assert.Equal((0, 1), (updated.Created, updated.Updated));

        // ファイルの中の重複と、登録の無い設備は拒否する
        var duplicated = await ImportAsync(client, "equipment-alarm-codes",
            "EquipmentAssetNo,AlarmCode,StopCause\n,A-200,原因1\n,A-200,原因2\nNO-SUCH,A-300,原因3\n");
        Assert.False(duplicated.Succeeded);
        Assert.Equal(2, duplicated.Errors.Count);

        var exported = await client.GetStringAsync("/api/masters/csv/equipment-alarm-codes");
        var lines = exported.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("EquipmentAssetNo,AlarmCode,StopCause,IsActive", lines[0].TrimStart('﻿'));
        Assert.Contains(",A-101,材料切れ（補充待ち）,true", lines[1]);
        Assert.StartsWith("EQ-01,A-101,", lines[2]);
    }

    private static async Task<CsvImportResult> ImportActualAsync(HttpClient client, string kind, string csv)
    {
        var content = new StringContent(csv, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/csv") { CharSet = "utf-8" };
        var response = await client.PostAsync($"/api/actuals/csv/{kind}", content);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CsvImportResult>())!;
    }

    private static async Task<CsvImportResult> ImportAsync(
        HttpClient client, string kind, string csv, bool dryRun = false)
    {
        var response = await PostCsvAsync(client, kind, csv, dryRun);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CsvImportResult>())!;
    }

    private static async Task<HttpResponseMessage> PostCsvAsync(
        HttpClient client, string kind, string csv, bool dryRun = false)
    {
        var content = new StringContent(csv, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/csv") { CharSet = "utf-8" };
        return await client.PostAsync($"/api/masters/csv/{kind}?dryRun={(dryRun ? "true" : "false")}", content);
    }
    [Fact]
    public async Task 品目CSVで既定ロケーションをコード参照できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        (await client.PostAsJsonAsync("/api/locations",
            new LocationRequest("LOC-A", LocationAreaType.MaterialWarehouse, null))).EnsureSuccessStatusCode();

        var result = await ImportAsync(client, "products", """
            Code,Name,Unit,Type,DefaultLocationCode
            P-001,部材A,個,Material,LOC-A
            """);
        Assert.True(result.Succeeded, string.Join(" / ", result.Errors.Select(e => e.Message)));
        var product = (await client.GetFromJsonAsync<List<ProductResponse>>("/api/products"))!
            .Single(p => p.Code == "P-001");
        Assert.Equal("LOC-A", product.DefaultLocationCode);

        // 登録の無いロケーションは行ごと弾く（推奨に出せない参照を通さない）
        var invalid = await ImportAsync(client, "products", """
            Code,Name,Unit,Type,DefaultLocationCode
            P-001,部材A,個,Material,LOC-X
            """);
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Message.Contains("LOC-X"));
    }

    [Fact]
    public async Task 三か月分のサンプル実績を取り込むとダッシュボードで週次月次と内訳を比べられる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        var masters = await PostBundleAsync(client, "masters", ZipDirectory(FindSampleDirectory()));
        Assert.True(masters.Succeeded, Describe(masters));
        // 同じ期間の生産計画（マスタでも実績でもないので、別フォルダから計画登録タブと同じ口で取り込む）
        var plans = await ImportAsync(client, "production-plans",
            await File.ReadAllTextAsync(Path.Combine(FindSampleDirectory("production-plans"), "production-plans.csv")));
        Assert.True(plans.Succeeded, string.Join(" / ", plans.Errors.Select(e => $"{e.Line}行目 {e.Message}")));

        // 指図・生産実績・設備稼働記録（equipment-logs）の3ファイル
        var bulk = await PostBundleAsync(client, "actuals", ZipDirectory(FindSampleDirectory("actual-csv-bulk")));
        Assert.True(bulk.Succeeded, Describe(bulk));
        Assert.Equal(3, bulk.Files.Count);

        // 月次：7月・8月・9月がそろい、不良率は改善していく
        var monthly = await client.GetFromJsonAsync<DashboardSummaryResponse>(
            "/api/dashboard/trend?from=2026-07-01&to=2026-09-30&unit=Month");
        Assert.Equal(["2026-07-01", "2026-08-01", "2026-09-01"], monthly!.Rows.Select(r => r.Key));
        Assert.All(monthly.Rows, r => Assert.True(r.GoodQuantity > 0));
        Assert.True(monthly.Rows[0].DefectRate > monthly.Rows[2].DefectRate);
        Assert.All(monthly.Rows, r => Assert.NotNull(r.UtilizationRate));

        // 週次：お盆休み（8/10の週）は実績なし
        var weekly = await client.GetFromJsonAsync<DashboardSummaryResponse>(
            "/api/dashboard/trend?from=2026-06-29&to=2026-09-20&unit=Week");
        Assert.Equal(12, weekly!.Rows.Count);
        var obon = weekly.Rows.Single(r => r.Key == "2026-08-10");
        Assert.Equal(0m, obon.GoodQuantity);
        Assert.Null(obon.UtilizationRate);

        // 内訳：夜勤は昼勤より不良率が高く、設備は5台とも出る
        var byShift = await client.GetFromJsonAsync<DashboardSummaryResponse>(
            "/api/dashboard/breakdown?from=2026-06-29&to=2026-09-20&axis=Shift");
        Assert.True(byShift!.Rows.Single(r => r.Key == "N 夜勤").DefectRate
                    > byShift.Rows.Single(r => r.Key == "D 昼勤").DefectRate);
        var byEquipment = await client.GetFromJsonAsync<DashboardSummaryResponse>(
            "/api/dashboard/breakdown?from=2026-06-29&to=2026-09-20&axis=Equipment");
        Assert.Equal(["EQ-01", "EQ-02", "EQ-03", "EQ-04", "EQ-05"], byEquipment!.Rows.Select(r => r.Key));
        var byLine = await client.GetFromJsonAsync<DashboardSummaryResponse>(
            "/api/dashboard/breakdown?from=2026-06-29&to=2026-09-20&axis=Line");
        Assert.Contains(byLine!.Rows, r => r.Key == "LN-MC" && r.UtilizationRate is not null);

        // 予実：生産計画のサンプル（samples/production-plans）は同じ期間なので、計画の無い生産は無く、達成率はおおむね100%前後
        var planActual = (await client.GetFromJsonAsync<List<ProductionPlanActualRow>>(
            "/api/production-plans/plan-actual?from=2026-06-29&to=2026-09-20"))!;
        Assert.All(planActual, r => Assert.True(r.PlannedQuantity > 0 || r.ActualQuantity == 0, $"{r.BusinessDate} {r.ProcessCode}"));
        Assert.All(planActual.GroupBy(r => r.ProcessCode), g =>
        {
            var rate = g.Sum(r => r.ActualQuantity) / g.Sum(r => r.PlannedQuantity);
            Assert.InRange(rate, 0.9m, 1.1m);
        });
        // お盆休みは計画0（計画上の休止）で、達成率を出さない
        var obonPlan = planActual.Single(r => r.BusinessDate == new DateOnly(2026, 8, 12) && r.ProcessCode == "PR-10");
        Assert.Equal((0m, 0m, (decimal?)null), (obonPlan.PlannedQuantity, obonPlan.ActualQuantity, obonPlan.AchievementRate));
        // 工具摩耗の週（8/24〜）は、前の週より加工の達成率が下がる
        decimal MachiningRate(DateOnly from) => planActual
            .Where(r => r.ProcessCode == "PR-10" && r.BusinessDate >= from && r.BusinessDate < from.AddDays(7))
            .Aggregate((a: 0m, p: 0m), (s, r) => (s.a + r.ActualQuantity, s.p + r.PlannedQuantity), s => s.a / s.p);
        Assert.True(MachiningRate(new DateOnly(2026, 8, 24)) < MachiningRate(new DateOnly(2026, 8, 17)));

        // 設備稼働記録CSVも単票APIと同じ判定を通る（停止には原因が要る、設備は資産番号で指す）
        var invalid = await Phase3TestData.ImportActualCsvAsync(client, "equipment-logs",
            "EquipmentAssetNo,Status,StartedAt,EndedAt,StopCause\n" +
            "EQ-01,Stopped,2026-09-21 08:00,2026-09-21 09:00,\n" +
            "EQ-99,Running,2026-09-21 08:00,2026-09-21 09:00,\n");
        Assert.False(invalid.Succeeded);
        Assert.Contains(invalid.Errors, e => e.Line == 2 && e.Message.Contains("停止原因"));
        Assert.Contains(invalid.Errors, e => e.Line == 3 && e.Message.Contains("EQ-99"));
    }

    // ---- ZIPによる一括取込・一括出力 ----

    [Fact]
    public async Task サンプルのマスタと実績をそれぞれZIPで一括取込できる()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);
        // README.md などCSV以外のファイルは無視される
        var masters = ZipDirectory(FindSampleDirectory());
        var actuals = ZipDirectory(FindSampleDirectory("actual-csv"));

        // 検証のみでは何も残らない
        var dry = await PostBundleAsync(client, "masters", masters, dryRun: true);
        Assert.True(dry.Succeeded, Describe(dry));
        Assert.Equal(21, dry.Files.Count);
        Assert.Empty((await client.GetFromJsonAsync<List<ProductResponse>>("/api/products"))!);

        var imported = await PostBundleAsync(client, "masters", masters);
        Assert.True(imported.Succeeded, Describe(imported));
        Assert.Equal(["01_work-centers.csv", "02_processes.csv"], imported.Files.Take(2).Select(f => f.FileName));
        var pump = (await client.GetFromJsonAsync<List<ProductResponse>>("/api/products"))!.Single(p => p.Code == "FG-1000");
        Assert.Equal(7, (await client.GetFromJsonAsync<List<BomItemResponse>>($"/api/products/{pump.Id}/bom"))!.Count);

        // 実績は同じ種別を番号違いで複数含む（05_consumptions と 07_consumptions）
        var actualResult = await PostBundleAsync(client, "actuals", actuals);
        Assert.True(actualResult.Succeeded, Describe(actualResult));
        Assert.Equal(30, actualResult.Files.Count);
        // 保全：突発依頼の実績で消耗品が引き落とされ、計画保全は指示のまま残る
        var maintenance = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Maintenance.MaintenanceOrderResponse>>(
            "/api/maintenance-orders?pageSize=100"))!.Items;
        Assert.Equal(MaintenanceOrderStatus.Completed, maintenance.Single(o => o.OrderNo == "SMP-MT-001").Status);
        Assert.Equal(MaintenanceOrderStatus.Instructed, maintenance.Single(o => o.OrderNo == "SMP-MT-003").Status);
        // 保全計画：SMP-MT-003 は設備と予定日で指した計画から発行され、その計画は指示済み、残りは計画のまま
        var plans = (await client.GetFromJsonAsync<List<Core.Contracts.Maintenance.MaintenancePlanResponse>>("/api/maintenance-plans"))!;
        Assert.Equal(3, plans.Count);
        Assert.Equal(MaintenancePlanStatus.Ordered,
            plans.Single(p => p.Id == maintenance.Single(o => o.OrderNo == "SMP-MT-003").MaintenancePlanId).Status);
        Assert.Equal(2, plans.Count(p => p.Status == MaintenancePlanStatus.Planned));
        var consumption = (await client.GetFromJsonAsync<List<Core.Contracts.Maintenance.MaintenancePartConsumptionRow>>(
            "/api/maintenance-orders/parts-consumption"))!;
        Assert.Contains(consumption, r => r.ProductCode == "MP-9002" && r.Quantity == 1m);
        // 治工具：TL-01 は利用実績で寿命の警告に入り、払い出したままの TL-03 は使用中
        var life = (await client.GetFromJsonAsync<List<Core.Contracts.Maintenance.ToolLifeStatusRow>>("/api/tool-usages/life-status"))!;
        Assert.True(life.Single(t => t.ToolCode == "TL-01").IsWarning);
        Assert.Equal(ToolStatus.InUse, life.Single(t => t.ToolCode == "TL-03").Status);
        // 校正：期限切れだった DV-03 は校正の記録で次回期限が延びる
        var devices = (await client.GetFromJsonAsync<List<InspectionDeviceResponse>>("/api/inspection-devices"))!;
        Assert.Equal(new DateOnly(2027, 9, 2), devices.Single(d => d.Code == "DV-03").CalibrationDueOn);
        // 在庫オペレーション：分割したロットが同じファイルの後の行で組立ラインへ移動している
        var stocks = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Inventory.StockResponse>>(
            "/api/inventory/stocks?pageSize=200"))!.Items;
        Assert.Contains(stocks, s => s.LotNumber == "R3005-260901-L" && s.LocationCode == "WIP-02" && s.Quantity == 100m);
        // 物流：工程払出のピッキングは期限切れの R3006-250801 を引き当てず、棚卸の確定で差異が在庫に反映される
        var pickings = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Inventory.PickingOrderResponse>>(
            "/api/picking-orders?pageSize=100"))!.Items;
        var processIssue = pickings.Single(p => p.OrderNo == "SMP-PK-001");
        Assert.Equal(PickingOrderStatus.Completed, processIssue.Status);
        Assert.DoesNotContain(processIssue.Lines, l => l.LotNumber == "R3006-250801");
        Assert.Contains(stocks, s => s.LotNumber == "MP9002-260901" && s.Quantity == 2m);
        var progress = (await client.GetFromJsonAsync<Core.Contracts.Inventory.WarehouseProgressResponse>(
            "/api/inventory/warehouse-progress?from=2026-01-01"))!;
        Assert.True(progress.Rows.Single(r => r.Kind == "在庫移動").OpenCount > 0);
        Assert.True(progress.Rows.Single(r => r.Kind == "棚卸").CompletedCount > 0);
        // 不適合：受入検査で自動起票された R3001-260902 の不適合は、ロット番号で指して承認まで進んでいる
        var sampleNcs = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Quality.NonconformanceResponse>>(
            "/api/nonconformances?pageSize=100"))!.Items;
        Assert.Equal(NonconformanceStatus.Closed, sampleNcs.Single(n => n.LotNumber == "R3001-260902").Status);
        Assert.Equal(NonconformanceStatus.ActionInstructed, sampleNcs.Single(n => n.ReportNo == "SMP-NC-001").Status);
        var samples = (await client.GetFromJsonAsync<List<Core.Contracts.Inventory.SampleStorageResponse>>("/api/sample-storages"))!;
        Assert.Equal(2, samples.Count);
        // 画面専用だった記録がどれもサンプルだけで入っている（CSV-08。各画面の一覧が空でない）
        Assert.NotEmpty((await client.GetFromJsonAsync<List<Core.Contracts.Maintenance.MaintenanceProcedureResponse>>("/api/maintenance-procedures"))!);
        Assert.NotEmpty((await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Maintenance.ToolUsageResponse>>("/api/tool-usages"))!.Items);
        Assert.NotEmpty((await client.GetFromJsonAsync<List<Core.Contracts.Maintenance.ToolIssueResponse>>("/api/tool-issues"))!);
        Assert.NotEmpty((await client.GetFromJsonAsync<List<InspectionDeviceCalibrationResponse>>(
            $"/api/inspection-devices/{devices.Single(d => d.Code == "DV-03").Id}/calibrations"))!);
        Assert.NotEmpty((await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Execution.TransferOrderResponse>>("/api/transfer-orders"))!.Items);
        Assert.NotEmpty((await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Inventory.StocktakeResponse>>("/api/stocktakes"))!.Items);
        // 出荷は判定を承認した SMP-SH-001 だけが出荷まで進み、保留の SMP-SH-002 は指示のまま残る
        var shipping = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Inventory.ShippingOrderResponse>>(
            "/api/shipping-orders"))!.Items;
        Assert.Equal(ShippingOrderStatus.Completed, shipping.Single(s => s.ShippingNo == "SMP-SH-001").Status);
        Assert.Equal(ShippingOrderStatus.Instructed, shipping.Single(s => s.ShippingNo == "SMP-SH-002").Status);
        // 少量のサンプルだけでも稼働監視を試せる（故障・停止を含む設備稼働記録）
        var logs = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Maintenance.EquipmentLogResponse>>(
            "/api/equipment-logs?pageSize=100"))!.Items;
        Assert.Contains(logs, l => l.Status == EquipmentLogStatus.Failure && l.StopCause != null);
        // リワーク指図は元指図 SMP-FG-001 を指し、承認まで進んでいる
        var orders = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Production.ManufacturingOrderResponse>>(
            "/api/manufacturing-orders?pageSize=100"))!.Items;
        var rework = orders.Single(o => o.OrderNo == "SMP-RW-001");
        Assert.Equal(ManufacturingOrderType.Rework, rework.OrderType);
        Assert.Equal(orders.Single(o => o.OrderNo == "SMP-FG-001").Id, rework.SourceOrderId);
        Assert.Equal(ManufacturingOrderStatus.Approved, rework.Status);
        // 受入検査の不合格：ロットは不良になり、不適合が自動で起票されている
        var ncs = (await client.GetFromJsonAsync<Core.Contracts.Common.PagedResult<Core.Contracts.Quality.NonconformanceResponse>>(
            "/api/nonconformances?pageSize=100"))!.Items;
        Assert.Contains(ncs, n => n.Source == NonconformanceSource.Inspection && n.LotNumber == "R3001-260902");
        // 期限切れのロットは、取り込んだ日によらず期限アラートに出る
        var expiring = (await client.GetFromJsonAsync<List<Core.Contracts.Inventory.StockResponse>>("/api/inventory/expiring"))!;
        Assert.Contains(expiring, s => s.LotNumber == "R3006-250801");

        // マスタと実績が混ざったZIPはどちらの一括取込でも受け付けない
        var mixed = ZipFiles(("01_processes.csv", "Code,Name\nPR-99,検査\n"), ("02_receiving.csv", "ProductCode,Quantity,LocationCode\nRM-3001,1,WH-M01\n"));
        var mixedToMasters = await PostBundleRawAsync(client, "masters", mixed);
        Assert.Equal(HttpStatusCode.BadRequest, mixedToMasters.StatusCode);
        Assert.Contains("02_receiving.csv", await mixedToMasters.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await PostBundleRawAsync(client, "actuals", mixed)).StatusCode);
    }

    [Fact]
    public async Task 一括取込は1ファイルでもエラーがあれば全ファイルを取り消す()
    {
        using var factory = new ApiFactory();
        using var client = await TestAuth.CreateAdminClientAsync(factory);

        var zip = ZipFiles(
            ("01_processes.csv", "Code,Name\nPR-01,組立\n"),
            ("02_products.csv", "Code,Name,Unit,Type\nP-001,部材,個,Material\nP-002,部材,個,NoSuchType\n"),
            ("03_locations.csv", "Code,AreaType\nLOC-1,MaterialWarehouse\n"));
        var result = await PostBundleAsync(client, "masters", zip);
        Assert.False(result.Succeeded);
        Assert.True(result.Files[0].Result.Succeeded);
        var failed = result.Files[1];
        Assert.Equal("02_products.csv", failed.FileName);
        Assert.Contains(failed.Result.Errors, e => e.Line == 3 && e.Message.Contains("NoSuchType"));
        Assert.Equal(["03_locations.csv"], result.NotProcessed);
        // 先に成功した 01_processes.csv も取り消されている
        Assert.Empty((await client.GetFromJsonAsync<List<ProcessResponse>>("/api/processes"))!);

        // ZIPでないもの・CSVの無いZIP・種別が分からないファイルは、取り込む前に拒否する
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostBundleRawAsync(client, "masters", Encoding.UTF8.GetBytes("Code,Name\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostBundleRawAsync(client, "masters", ZipFiles(("README.md", "# x")))).StatusCode);
        var unknown = await PostBundleRawAsync(client, "masters", ZipFiles(("01_processes.csv", "Code,Name\nPR-01,組立\n"), ("02_unknown.csv", "A\n1\n")));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<List<ProcessResponse>>("/api/processes"))!);

        // 展開すると大きすぎるファイル（ZIP爆弾）は展開の途中で打ち切る
        var bomb = ZipFiles(("01_processes.csv", "Code,Name\n" + new string('x', 6 * 1024 * 1024)));
        var bombResponse = await PostBundleRawAsync(client, "masters", bomb);
        Assert.Equal(HttpStatusCode.BadRequest, bombResponse.StatusCode);
        Assert.Contains("大きすぎ", await bombResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task 一括取込はZIP内の全種別の権限が必要()
    {
        using var factory = new ApiFactory();
        using var admin = await TestAuth.CreateAdminClientAsync(factory);
        using var manager = await TestAuth.CreateUserClientAsync(
            factory, admin, "manager1", "Passw0rd123", MesRoles.ProductionManager);

        // 生産管理担当者は工程を取り込めるが、ユーザーは取り込めない。混ざったZIPは1件も反映しない
        var zip = ZipFiles(
            ("01_processes.csv", "Code,Name\nPR-01,組立\n"),
            ("02_users.csv", "UserName,DisplayName,InitialPassword\nop9,作業者,Passw0rd123\n"));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostBundleRawAsync(manager, "masters", zip)).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<ProcessResponse>>("/api/processes"))!);
        Assert.True((await PostBundleAsync(manager, "masters", ZipFiles(("01_processes.csv", "Code,Name\nPR-01,組立\n")))).Succeeded);

        // 実績も同じ（作業者は受入を取り込めない）
        using var operator_ = await TestAuth.CreateUserClientAsync(
            factory, admin, "operator1", "Passw0rd123", MesRoles.Operator);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostBundleRawAsync(operator_, "actuals",
            ZipFiles(("01_receiving.csv", "ProductCode,Quantity,LocationCode\nX,1,Y\n")))).StatusCode);
    }

    [Fact]
    public async Task 全マスタを番号付きZIPで出力しそのまま別のDBへ取り込める()
    {
        // 番号の順はマスタでない種別（生産計画）を除く全種別を網羅している（種別を追加したら ImportOrder か Standalone に入れる）
        Assert.Equal(
            MesApp.Api.Services.MasterCsvKinds.All.Select(k => k.Kind).Order(),
            MesApp.Api.Services.MasterCsvKinds.ImportOrder.Concat(MesApp.Api.Services.MasterCsvKinds.Standalone).Order());

        byte[] exported;
        using (var source = new ApiFactory())
        {
            using var admin = await TestAuth.CreateAdminClientAsync(source);
            Assert.True((await PostBundleAsync(admin, "masters", ZipDirectory(FindSampleDirectory()))).Succeeded);
            Assert.True((await ImportAsync(admin, "production-plans",
                "BusinessDate,ProductCode,ProcessCode,WorkCenterCode,PlannedQuantity\n2026-10-01,FG-1000,PR-10,LN-MC,80\n")).Succeeded);
            var response = await admin.GetAsync("/api/masters/csv/bundle");
            response.EnsureSuccessStatusCode();
            Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
            exported = await response.Content.ReadAsByteArrayAsync();

            // 参照を絞っている種別（ユーザー等）は、管理者以外の出力には入らない
            using var manager = await TestAuth.CreateUserClientAsync(
                source, admin, "manager1", "Passw0rd123", MesRoles.ProductionManager);
            var managerNames = EntryNames(await manager.GetByteArrayAsync("/api/masters/csv/bundle"));
            Assert.DoesNotContain("18_users.csv", managerNames);
            Assert.Contains("04_products.csv", managerNames);
        }
        var names = EntryNames(exported);
        // 生産計画はマスタではないので、計画があっても一括出力には入らない
        Assert.Equal(21, names.Count);
        Assert.Equal("01_work-centers.csv", names[0]);
        Assert.Equal("20_maintenance-procedures.csv", names[^2]);
        Assert.Equal("21_equipment-alarm-codes.csv", names[^1]);

        // パスワードは出力しないため、ユーザー系を除けば空のDBへそのまま取り込める
        using var target = new ApiFactory();
        using var targetAdmin = await TestAuth.CreateAdminClientAsync(target);
        var roundTrip = await PostBundleAsync(targetAdmin, "masters", ExcludeEntries(exported, "18_users.csv", "19_user-skills.csv"));
        Assert.True(roundTrip.Succeeded, Describe(roundTrip));
        var products = (await targetAdmin.GetFromJsonAsync<List<ProductResponse>>("/api/products"))!;
        Assert.Equal(12, products.Count);
        Assert.Equal("WH-P01", products.Single(p => p.Code == "FG-1000").DefaultLocationCode);
        Assert.Empty((await targetAdmin.GetFromJsonAsync<List<ProductionPlanResponse>>("/api/production-plans"))!);

        // 生産計画のCSVを入れたZIPは、マスタの一括取込で受け付けない（計画登録タブから取り込む）
        var withPlan = await PostBundleRawAsync(targetAdmin, "masters", ZipFiles(
            ("01_processes.csv", "Code,Name\nPR-99,検査\n"),
            ("02_production-plans.csv", "BusinessDate,ProductCode,ProcessCode,PlannedQuantity\n2026-10-01,FG-1000,PR-99,1\n")));
        Assert.Equal(HttpStatusCode.BadRequest, withPlan.StatusCode);
        Assert.Contains("02_production-plans.csv", await withPlan.Content.ReadAsStringAsync());
        Assert.DoesNotContain((await targetAdmin.GetFromJsonAsync<List<ProcessResponse>>("/api/processes"))!, p => p.Code == "PR-99");
    }

    private static string Describe(CsvBundleImportResult result) =>
        string.Join(" / ", result.Files.SelectMany(f => f.Result.Errors.Select(e => $"{f.FileName} {e.Line}行目 {e.Message}")));

    private static async Task<CsvBundleImportResult> PostBundleAsync(
        HttpClient client, string area, byte[] zip, bool dryRun = false)
    {
        var response = await PostBundleRawAsync(client, area, zip, dryRun);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CsvBundleImportResult>())!;
    }

    private static Task<HttpResponseMessage> PostBundleRawAsync(
        HttpClient client, string area, byte[] zip, bool dryRun = false)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "bundle.zip");
        return client.PostAsync($"/api/{area}/csv/bundle?dryRun={(dryRun ? "true" : "false")}", content);
    }

    private static byte[] ZipDirectory(string directory) =>
        ZipFiles([.. Directory.GetFiles(directory).Select(f => (Path.GetFileName(f), File.ReadAllText(f)))]);

    private static byte[] ZipFiles(params (string Name, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            foreach (var (name, text) in files)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }

    private static List<string> EntryNames(byte[] zip)
    {
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        return [.. archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal)];
    }

    private static byte[] ExcludeEntries(byte[] zip, params string[] excluded)
    {
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        return ZipFiles([.. archive.Entries
            .Where(e => !excluded.Contains(e.FullName))
            .Select(e =>
            {
                using var reader = new StreamReader(e.Open());
                return (e.FullName, reader.ReadToEnd());
            })]);
    }
}
