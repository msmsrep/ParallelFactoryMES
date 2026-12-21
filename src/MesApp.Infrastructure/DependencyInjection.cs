using MesApp.Core.Abstractions;
using MesApp.Core.Entities;
using MesApp.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MesApp.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMesAppInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()
                      ?? new DatabaseOptions();

        services.AddDbContext<MesAppDbContext>(db => UseProvider(db, options));

        // AuditLogger は記録日を工場のタイムゾーンで持つため IBusinessDateService に依存する。
        // 実装（BusinessDateService）はホスト側（MesApp.Api）で登録する
        services.AddScoped<IAuditLogger, AuditLogger>();
        return services;
    }

    /// <summary>
    /// 設定されたプロバイダーでDbContextを構成する（Spec.md 4章）。
    /// マイグレーションはプロバイダーごとに別物になる（EF Coreの制約）ため、SQLiteはこのプロジェクトの
    /// <c>Migrations/</c>、PostgreSQL・SQL Serverはそれぞれ専用のプロジェクトから読む
    /// </summary>
    public static DbContextOptionsBuilder UseProvider(DbContextOptionsBuilder db, DatabaseOptions options) =>
        options.Provider switch
        {
            DatabaseProviders.Sqlite => db.UseSqlite(ResolveSqliteConnectionString(options.ConnectionString),
                sqlite => sqlite.CommandTimeout(CommandTimeoutSeconds)),
            DatabaseProviders.PostgreSql => db.UseNpgsql(options.ConnectionString, npgsql => npgsql
                .MigrationsAssembly(PostgreSqlMigrationsAssembly)
                .CommandTimeout(CommandTimeoutSeconds)),
            DatabaseProviders.SqlServer => db.UseSqlServer(options.ConnectionString, sqlServer => sqlServer
                .MigrationsAssembly(SqlServerMigrationsAssembly)
                .CommandTimeout(CommandTimeoutSeconds)),
            _ => throw new InvalidOperationException(
                $"不明なDBプロバイダー '{options.Provider}' が設定されています（Database:Provider）。" +
                $"{string.Join(" / ", DatabaseProviders.All.Select(p => $"'{p}'"))} のいずれかを指定してください。"),
        };

    private const int CommandTimeoutSeconds = 30;
    private const string PostgreSqlMigrationsAssembly = "MesApp.Migrations.PostgreSql";
    private const string SqlServerMigrationsAssembly = "MesApp.Migrations.SqlServer";

    /// <summary>
    /// SQLite接続文字列のData Sourceを書き込み可能な絶対パスへ解決する。
    /// 相対パス（既定の"mesapp.db"）は実行ファイルの隣に作られてしまい、MSIX配布時に書き込めないため。
    /// </summary>
    private static string ResolveSqliteConnectionString(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);

        // インメモリDB（:memory: / Mode=Memory）はファイルではないので触らない
        if (string.IsNullOrWhiteSpace(builder.DataSource)
            || builder.Mode == SqliteOpenMode.Memory
            || builder.DataSource == ":memory:")
        {
            return connectionString;
        }

        builder.DataSource = MesAppDataDirectory.Resolve(builder.DataSource);
        return builder.ToString();
    }

    /// <summary>
    /// 起動時のDB初期化：マイグレーション適用と、SQLite利用時の追加処理（Spec.md 4章）
    /// </summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MesAppDbContext>();
        await db.Database.MigrateAsync();
        await BackfillPendingAdjustmentKeysAsync(db);

        if (db.Database.IsSqlite())
        {
            await InitializeSqliteAsync(db);
        }
    }

    /// <summary>
    /// <c>InventoryAdjustmentRequest.PendingLotId</c>（承認待ちを同じロット×ロケーションに1件に限る一意索引の列）を、
    /// 列の追加前からある承認待ちへ埋める（docs-dev/InventoryApprovalTasks.md 決定事項3-1）。3プロバイダーで同じに動くよう LINQ で行う。
    /// </summary>
    /// <remarks>
    /// 列の追加前に同じ在庫へ承認待ちが2件以上できていたら、古い1件にだけ埋める（残りに埋めると一意索引に反して起動できない。
    /// 残りは今までどおり状態での判定で守られ、承認・却下・取下げで閉じられる）。埋めた後は対象が0件になる。
    /// </remarks>
    private static async Task BackfillPendingAdjustmentKeysAsync(MesAppDbContext db)
    {
        var pending = await db.InventoryAdjustmentRequests
            .Where(r => r.Status == InventoryAdjustmentRequestStatus.Pending)
            .OrderBy(r => r.Id)
            .ToListAsync();
        var taken = pending.Where(r => r.PendingLotId is not null).Select(r => (r.LotId, r.LocationId)).ToHashSet();
        foreach (var request in pending.Where(r => r.PendingLotId is null))
        {
            if (taken.Add((request.LotId, request.LocationId)))
            {
                request.PendingLotId = request.LotId;
            }
        }
        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// SQLiteだけの初期化：WALモードの有効化と、以前からあるDBの監査ログ記録日の埋め戻し
    /// </summary>
    private static async Task InitializeSqliteAsync(MesAppDbContext db)
    {
        // WALは一度設定するとDBファイルに永続化される。busy_timeoutは接続ごとのためEF側のCommandTimeoutと併用
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        await BackfillAuditRecordedOnAsync(db);
    }

    /// <summary>
    /// <c>AuditLog.RecordedOn</c>（期間絞り込み用の記録日）を、列の追加前からある行へ埋める。
    /// 埋めないと「先月の監査ログ」に古い行が出てこない／既定値のまま混ざる（Spec.md 7.6）。
    /// </summary>
    /// <remarks>
    /// <c>Timestamp</c> はオフセット付きISO形式のTEXTで保存されるため、SQLite側でローカル時刻へ
    /// 直してから日付を取る（記録日はローカル日付。<c>AuditLog.RecordedOn</c> 参照）。
    /// 既定値の行だけを対象にするので、2回目以降は索引で即座に0件になる。
    /// <para>
    /// ここだけはサーバーのローカルタイム（SQLiteの <c>'localtime'</c>）で埋める。SQLiteは任意の
    /// タイムゾーンへ変換できず、<c>BusinessDay:TimeZone</c> を当てられないため。対象は列の追加前に
    /// 書かれた過去行だけの一度きりの穴埋めなので、近似で足りる（以降は <c>AuditLogger</c> が
    /// 工場のタイムゾーンで書く）。
    /// </para>
    /// </remarks>
    private static async Task BackfillAuditRecordedOnAsync(MesAppDbContext db) =>
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE AuditLogs SET RecordedOn = date(Timestamp, 'localtime') WHERE RecordedOn = '0001-01-01'");
}
