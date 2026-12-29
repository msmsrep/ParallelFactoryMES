using System.Globalization;
using MesApp.Api.Services;
using MesApp.Api.Services.FolderLink;
using MesApp.Api.Services.Webhooks;
using MesApp.Api.Localization;
using MesApp.Core.Abstractions;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace MesApp.Api;

/// <summary>
/// Webアプリの組み立てと初期化。Program.cs（サーバー実行）とMesApp.Desktop（単独PC向けMSIX配布）の
/// 双方が同じ起点を使うために切り出している。
/// </summary>
public static class MesAppHost
{
    /// <summary>サービス登録とミドルウェアパイプラインを構成したWebApplicationを返す</summary>
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Blazor WASMクライアントの静的配信（Spec.md 2.1：Webクライアントの静的配信もAPIが担う）。
        // 非Development環境（テスト・zip配布のdotnet run等）でも静的Webアセットを解決できるようにする
        if (!builder.Environment.IsProduction())
        {
            builder.WebHost.UseStaticWebAssets();
        }

        // MesApp.Desktopから起動するとエントリアセンブリがAPIではなくなり、コントローラの自動探索が働かない。
        // このアセンブリを明示登録する（重複登録するとルートが二重になるため存在チェックを挟む）。
        builder.Services.AddControllers(options =>
            {
                options.Filters.Add<MustChangePasswordFilter>();
                options.Filters.Add<MesAppExceptionFilter>();
            })
            .ConfigureApplicationPartManager(manager =>
            {
                var apiAssembly = typeof(MesAppHost).Assembly;
                if (!manager.ApplicationParts.OfType<AssemblyPart>().Any(part => part.Assembly == apiAssembly))
                {
                    manager.ApplicationParts.Add(new AssemblyPart(apiAssembly));
                }
            });
        // OpenAPI 文書：画面用の API を含む既定の文書（v1）は開発環境だけ。連携API の文書は全環境（Spec.md 3.8 連携API）
        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddOpenApi();
        }
        builder.Services.AddIntegrationOpenApi();
        builder.Services.AddHttpContextAccessor();
        // MesAppExceptionFilterで拾わない想定外の例外も、本文なしの500ではなくProblemDetailsで返す
        builder.Services.AddProblemDetails();

        // DB・監査ログ（Spec.md 4章・7.6）
        builder.Services.AddMesAppInfrastructure(builder.Configuration);

        // ASP.NET Core Identity（Spec.md 7.4）
        builder.Services
            .AddIdentityCore<AppUser>(options =>
            {
                options.Password.RequiredLength = 8;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireLowercase = true;
                options.Password.RequireDigit = true;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                options.User.AllowedUserNameCharacters =
                    "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@";
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<MesAppDbContext>()
            .AddSignInManager()
            // 管理者によるパスワードリセット（ユーザーCSVの InitialPassword を含む）は
            // リセット用トークンを発行してから使う。プロバイダが無いと発行で例外になる
            .AddDefaultTokenProviders();

        // JWT認証（アクセストークン。リフレッシュはRefreshTokenService＋HttpOnly Cookie）
        builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
        builder.Services.AddSingleton<SigningKeyProvider>();
        builder.Services.AddScoped<JwtTokenService>();
        builder.Services.AddScoped<RefreshTokenService>();
        builder.Services.AddSingleton<IBusinessDateService, BusinessDateService>();
        builder.Services.AddSingleton<PrintSettingsService>();
        builder.Services.AddSingleton<NonconformancePhotoSettings>();
        builder.Services.AddSingleton<WorkOrderApprovalSettings>();
        builder.Services.AddScoped<NumberingService>();
        builder.Services.AddScoped<InventoryService>();
        builder.Services.AddScoped<LotStatusService>();
        builder.Services.AddScoped<AdjustmentDayTotalService>();
        builder.Services.AddScoped<LotOperationService>();
        builder.Services.AddScoped<NonconformanceService>();
        builder.Services.AddScoped<ShippingService>();
        builder.Services.AddScoped<ShipmentJudgmentService>();
        builder.Services.AddScoped<PickingService>();
        builder.Services.AddScoped<StocktakeService>();
        builder.Services.AddScoped<ToolIssueService>();
        builder.Services.AddScoped<ProductStructureService>();
        builder.Services.AddScoped<WorkOrderStatusService>();
        builder.Services.AddScoped<EquipmentStatusService>();
        builder.Services.AddScoped<WorkOrderDispatchService>();
        builder.Services.AddScoped<MasterCsvService>();
        builder.Services.AddScoped<ReceivingService>();
        builder.Services.AddScoped<DashboardService>();
        builder.Services.AddScoped<OnboardingService>();
        builder.Services.AddScoped<ProductionPlanService>();
        builder.Services.AddScoped<ManufacturingOrderService>();
        // 設備イベントの受信（Spec.md 3.8 連携API。docs-dev/EquipmentEventTasks.md）
        builder.Services.Configure<EquipmentEventOptions>(builder.Configuration.GetSection(EquipmentEventOptions.SectionName));
        builder.Services.AddScoped<EquipmentEventService>();
        builder.Services.AddScoped<WorkOrderExecutionService>();
        builder.Services.AddScoped<InspectionService>();
        builder.Services.AddScoped<MaintenanceOrderService>();
        builder.Services.AddScoped<ShopFloorReportService>();
        builder.Services.AddScoped<InspectionDeviceService>();
        builder.Services.AddScoped<TransferOrderService>();
        builder.Services.AddScoped<SampleStorageService>();
        builder.Services.AddScoped<ActualCsvService>();
        builder.Services.AddScoped<CsvIntake>();
        builder.Services.AddScoped<IdempotencyService>();
        // フォルダ連携（Spec.md 3.8）。FolderLink:Root が空なら常駐処理は何もしない
        builder.Services.Configure<FolderLinkOptions>(builder.Configuration.GetSection(FolderLinkOptions.SectionName));
        builder.Services.AddSingleton<FolderLinkService>();
        builder.Services.AddHostedService<FolderLinkWorker>();
        // Webhook（Spec.md 3.8）。秘密の値の暗号化に Data Protection を使うので、鍵をデータディレクトリに残す
        // （既定の置き場所は Docker では再起動で消え、復号できなくなる。Spec.md 7.7 の退避の対象）
        builder.Services.AddDataProtection()
            .SetApplicationName("ParallelFactoryMES")
            .PersistKeysToFileSystem(new DirectoryInfo(MesAppDataDirectory.Resolve(
                builder.Configuration["DataProtection:KeysDirectory"] is { Length: > 0 } keysDirectory
                    ? keysDirectory
                    : "dataprotection-keys")));
        builder.Services.AddSingleton<WebhookSecrets>();
        builder.Services.AddScoped<WebhookPublisher>();
        builder.Services.Configure<WebhookOptions>(builder.Configuration.GetSection(WebhookOptions.SectionName));
        // リダイレクトは追わない（送信先が知らない場所へ本文と署名を転送させないため。3xx は失敗として止める）
        builder.Services.AddHttpClient(WebhookDispatcher.HttpClientName, client =>
            {
                // 待ち時間は送信ごとに WebhookOptions.TimeoutSeconds で切る
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("ParallelFactoryMES-Webhook/1");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<WebhookDispatcher>();
        builder.Services.AddHostedService<WebhookDispatchWorker>();

        // 既定は JWT（画面用 API）。APIキーは連携API の Controller が明示したときだけ使う（ApiKeyAuthentication.IntegrationSchemes）
        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthentication.Scheme, null);

        // 検証鍵はDIのSigningKeyProvider（シングルトン）から取る。
        // ここで別インスタンスを作ると、鍵ファイルが無い初回に発行側と検証側で別の鍵が生まれる
        builder.Services
            .AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<SigningKeyProvider, IOptions<JwtOptions>>((options, keyProvider, jwtOptions) =>
            {
                var jwt = jwtOptions.Value;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = keyProvider.Key,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1),
                };
                // 無効化・ロール変更・パスワード変更を発行済みトークンにも即時に効かせる（Spec.md 7.4）
                options.Events = new JwtBearerEvents { OnTokenValidated = AccessTokenValidation.ValidateAsync };
            });

        builder.Services.AddAuthorization();

        var app = builder.Build();

        // リバースプロキシでHTTPSを終端する配置向け。後続（Cookieの Secure・監査ログのIP）が
        // 元の接続を見られるよう、パイプラインの先頭に置く（Spec.md 7.4）
        app.UseTrustedForwardedHeaders();

        // CSP・クリックジャッキング対策などのブラウザ向けヘッダ（Spec.md 7.4）。エラー応答にも付くよう例外ハンドラより前に置く
        app.UseSecurityHeaders();

        // 想定外の例外のフォールバック（開発環境では先に開発者例外ページが処理する）
        app.UseExceptionHandler();

        // 表示言語（UICulture）だけを Accept-Language で切り替える（応答の文言は ApiText.T が訳す）。数値・日付の書式（Culture）は
        // サーバーの既定のまま変えない（言語によって CSV やログの書式が変わらないようにする。Spec.md 7.9）
        var formatCulture = CultureInfo.CurrentCulture;
        app.UseRequestLocalization(options =>
        {
            options.DefaultRequestCulture = new RequestCulture(formatCulture, new CultureInfo(MesCultures.Default));
            options.SupportedCultures = [formatCulture];
            options.SupportedUICultures = [.. MesCultures.All.Select(c => new CultureInfo(c))];
            options.RequestCultureProviders = [new AcceptLanguageHeaderRequestCultureProvider()];
        });

        // /openapi/{文書名}.json。登録した文書だけが出る（本番は integration-v1 だけ。ほかの名前は404）
        app.MapOpenApi();

        // Blazor WASMクライアントの配信（index.html・_framework・css）
        app.UseBlazorFrameworkFiles();
        app.UseStaticFiles();

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        // クライアント側ルーティングのフォールバック（/manufacturing-orders 等の直接アクセス）。
        // api/ 配下で未マッチのものは404にする。除外しないとフォールバックが拾い、
        // 打ち間違い・未実装のAPIパスがindex.htmlの200になって、
        // 呼び出し側は404ではなくJSONパース失敗という無関係なエラーを受け取る
        app.MapFallback("api/{**rest}", () => Results.Problem(
            title: ApiText.T("指定されたAPIは存在しません。"), statusCode: StatusCodes.Status404NotFound));
        app.MapFallbackToFile("index.html");

        return app;
    }

    /// <summary>DB初期化（マイグレーション適用・SQLite WAL）とロール・初期管理者シード</summary>
    public static async Task InitializeAsync(WebApplication app)
    {
        await app.Services.InitializeDatabaseAsync();
        await IdentitySeeder.SeedAsync(app.Services, app.Configuration);
    }
}
