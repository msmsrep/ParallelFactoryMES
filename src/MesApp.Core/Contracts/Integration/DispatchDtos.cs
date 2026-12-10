namespace MesApp.Core.Contracts.Integration;

/// <summary>
/// 連携API の差立の受け口（B-10-20。関連アプリ APS が割付結果を差立として送る。docs-dev/ApsIntegrationTasks.md APSI-04）。
/// 作業指示ごとに設備と着手順を指定する。割当作業者は変えない（今の値のまま）
/// </summary>
public record IntegrationDispatchRequest(List<IntegrationDispatchItem> Items);

/// <param name="WorkOrderNo">作業指示番号（指図番号-工程順序2桁）</param>
/// <param name="EquipmentAssetNo">割り当てる設備の資産番号</param>
/// <param name="DispatchOrder">着手順（空なら着手順を外す）</param>
public record IntegrationDispatchItem(string WorkOrderNo, string EquipmentAssetNo, int? DispatchOrder);

/// <summary>差立の結果。1件ごとの採否を送った順に返す</summary>
/// <param name="Applied">反映したか（dryRun、または atomic で1件でも拒否なら false）</param>
/// <param name="DryRun">判定だけ行ったか</param>
public record IntegrationDispatchResult(
    bool Applied, bool DryRun, int Accepted, int Rejected, List<IntegrationDispatchItemResult> Items);

/// <param name="Index">要求の items の位置（0 から）</param>
/// <param name="Accepted">差立の規則を通ったか（反映したかは <see cref="IntegrationDispatchResult.Applied"/> も見る）</param>
/// <param name="Code">拒否の種別（WorkOrderNotFound / Duplicate / InvalidStatus / UserNotFound / Skill / EquipmentNotFound / EquipmentUnavailable / NotCandidate）</param>
/// <param name="Message">拒否の理由（Accept-Language の言語）</param>
public record IntegrationDispatchItemResult(int Index, string WorkOrderNo, bool Accepted, string? Code, string? Message);
