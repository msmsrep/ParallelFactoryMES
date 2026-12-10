using MesApp.Core.Contracts.Masters;

namespace MesApp.Core.Contracts.Integration;

/// <summary>
/// 生産計画の期間置換の結果（連携API <c>production-plans/replace</c>。A-30-10-01。docs-dev/ApsIntegrationTasks.md APSI-05）
/// </summary>
/// <param name="From">置き換えた範囲の最初の製造日</param>
/// <param name="To">置き換えた範囲の最後の製造日（含む）</param>
/// <param name="Deleted">範囲から消した計画の件数（取込に失敗したら 0）</param>
/// <param name="Import">本文の取込結果（CSV 取込と同じ形。<c>Created</c> が足した件数）</param>
public record ProductionPlanReplaceResult(DateOnly From, DateOnly To, int Deleted, CsvImportResult Import);
