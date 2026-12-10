using System.Globalization;
using MesApp.Api.Localization;
using MesApp.Core.Contracts.Masters;
using MesApp.Core.Contracts.Production;
using MesApp.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

// 実績CSVのうち製造指図（A-20-10-01 / B-10-10-01。登録・承認・展開は ManufacturingOrderService）
public sealed partial class ActualCsvService
{
    /// <summary>
    /// 製造指図（A-20-10-01）。1行＝1指図で、列の指定に応じて承認（A-20-20-01）・工程展開（B-10-10-01）まで進める。
    /// 後続の実績CSVは作業指示を「指図番号＋工程順序」で指すため、指図番号はここで確定させる
    /// </summary>
    private async Task<int> ImportManufacturingOrdersAsync(
        CsvTable table, List<CsvImportError> errors, string? userId, CancellationToken ct)
    {
        var productIds = await db.Products.AsNoTracking().Where(p => p.IsActive)
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.Ordinal, ct);

        var created = 0;
        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            // 作業指示番号は「指図番号-工程順序2桁」になるため、その分を残す
            var orderNo = reader.Text("OrderNo", null, 46);
            reader.RequiredText("ProductCode");
            var productId = reader.Reference("ProductCode", null, productIds, "有効な品目");
            var quantity = reader.NumberOrNull("Quantity", null, 0.000001m);
            var dueDate = reader.DateOrNull("DueDate", null);
            var orderType = reader.Enum("OrderType", ManufacturingOrderType.Normal, CsvEnumLabels.OrderTypes);
            var sourceOrderNo = reader.Text("SourceOrderNo", null);
            var note = reader.Text("Note", null, 1000);
            var approve = reader.Bool("Approve", false);
            var expand = reader.Bool("Expand", false);
            var outputLotNumber = reader.Text("OutputLotNumber", null, 60);
            if (quantity is null && !reader.Failed)
            {
                reader.Fail(ApiText.T("Quantity（指図数量）は必須です。"));
            }
            if (expand && !approve)
            {
                reader.Fail(ApiText.T("工程展開は承認済みの指図だけに行えます。Expand を true にするときは Approve も true にしてください。"));
            }
            if (outputLotNumber is not null && !expand)
            {
                reader.Fail(ApiText.T("OutputLotNumber（産出ロット番号）は工程展開するとき（Expand=true）だけ指定できます。"));
            }

            int? sourceOrderId = null;
            if (sourceOrderNo is not null)
            {
                // 前の行で登録した指図も保存済みなので、DBを引けば同じファイル内の指図を指せる
                sourceOrderId = await db.ManufacturingOrders.Where(o => o.OrderNo == sourceOrderNo)
                    .Select(o => (int?)o.Id).FirstOrDefaultAsync(ct);
                if (sourceOrderId is null)
                {
                    reader.Fail(ApiText.T("元指図 '{0}' は登録されていません（SourceOrderNo）。", sourceOrderNo));
                }
            }
            if (reader.Failed)
            {
                continue;
            }

            var outcome = await orders.CreateAsync(
                new CreateManufacturingOrderRequest(productId!.Value, quantity!.Value, dueDate, orderType, sourceOrderId, note),
                orderNo, userId, ct);
            if (outcome.Order is { } order && approve)
            {
                outcome = await orders.ApproveAsync(order, userId, ct);
                if (outcome.Order is not null && expand)
                {
                    outcome = await orders.ExpandAsync(order, outputLotNumber, ct);
                }
            }
            if (outcome.Error is not null)
            {
                FailRow(reader, outcome.Error);
                continue;
            }
            created++;
        }
        return created;
    }

    /// <summary>状態つきの製造指図CSVで、実績CSVの列の後ろに足す列（APS 連携。docs-dev/ApsIntegrationTasks.md APSI-01）</summary>
    public const string StatusColumn = "Status";

    /// <summary>
    /// 製造指図一覧の状態つきCSV（実績CSV <c>manufacturing-orders</c> の列 ＋ <c>Status</c>）。
    /// 関連アプリ（APS）が指図と状態を取り込むための出力。区分・状態は列挙の名前で出す（表示言語で変わらないように）。
    /// <c>Approve</c>・<c>Expand</c>・<c>OutputLotNumber</c> は空にする：そのまま実績CSVとして取り込み直しても、
    /// 承認・展開まで進めて二重に動かさないため（状態は <c>Status</c> で表す）。
    /// <paramref name="orders"/> は品目・元指図を読み込んだ状態で、ID の昇順（元指図が先に来る）で渡す
    /// </summary>
    public static string FormatManufacturingOrdersWithStatus(IEnumerable<ManufacturingOrder> orders)
    {
        var columns = ActualCsvKinds.Find(ActualCsvKinds.ManufacturingOrders)!.Info.Columns
            .Select(c => c.Name).Append(StatusColumn).ToArray();
        var rows = orders.Select(o => columns.Select(column => column switch
        {
            "OrderNo" => o.OrderNo,
            "ProductCode" => o.Product!.Code,
            // DB によって 10.0 のように桁が付くので、余分な0を落とす（プロバイダーで出力が変わらないように）
            "Quantity" => o.Quantity.ToString("0.##########", CultureInfo.InvariantCulture),
            "DueDate" => o.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "OrderType" => o.OrderType.ToString(),
            "SourceOrderNo" => o.SourceOrder?.OrderNo,
            "Note" => o.Note,
            StatusColumn => o.Status.ToString(),
            _ => null,
        }).ToArray());
        return CsvFile.Format(columns, rows);
    }
}
