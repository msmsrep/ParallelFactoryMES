using MesApp.Client.Web.Shared;
using Microsoft.Extensions.Localization;

namespace MesApp.Client.Web.Layout;

/// <summary>
/// メニューの表示名をパスから引く（<c>NavMenu.razor</c> と、導入ナビで機能ごとに使うメニューを挙げるところで使う）
/// </summary>
public static class NavMenuLabels
{
    public static string Of(string path, IStringLocalizer<UiText> L) => path switch
    {
        "" => L["ダッシュボード"],
        "production-plans" => L["生産計画・予実"],
        "manufacturing-orders" => L["製造指図"],
        "dispatch" => L["差立"],
        "work-orders" => L["作業指示"],
        "process-progress" => L["工程進捗・トラブル"],
        "productivity" => L["生産性モニタリング"],
        "work-time" => L["作業時間"],
        "receiving" => L["受入"],
        "inventory" => L["在庫照会・操作"],
        "picking" => L["出庫・払出"],
        "shipping" => L["出荷管理"],
        "transfer-orders" => L["搬送指示"],
        "stocktakes" => L["棚卸"],
        "warehouse-operations" => L["倉庫業務"],
        "inspections" => L["検査管理"],
        "nonconformances" => L["不適合管理"],
        "quality-analysis" => L["品質分析"],
        "shipment-judgments" => L["出荷判定"],
        "traceability" => L["トレーサビリティ"],
        "maintenance" => L["設備保全"],
        "tool-management" => L["治工具管理"],
        "onboarding" => L["導入ナビ"],
        "masters" => L["マスタ管理"],
        "actual-csv" => L["実績CSV取込"],
        "audit-logs" => L["監査ログ"],
        "folder-link" => L["フォルダ連携"],
        "api-keys" => L["APIキー"],
        "webhooks" => L["Webhook"],
        "about" => L["このアプリについて"],
        _ => path,
    };
}
