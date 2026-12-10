using MesApp.Api.Services.Webhooks;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Entities;
using MesApp.Core.Localization;

namespace MesApp.Api.Services;

/// <summary>
/// 設備マスタの状態（<see cref="EquipmentStatus"/>）の変更を1か所に集める（E-10-10。docs-dev/ApsIntegrationTasks.md APSI-06）。
/// 設備マスタの画面・マスタCSV・保全実績のどの経路で変えても Webhook <c>equipment.status-changed</c> を積む
/// （ロット・作業指示の状態と同じく「状態を変える唯一の経路」で積む）。保存は呼び出し側
/// </summary>
public sealed class EquipmentStatusService(WebhookPublisher webhooks)
{
    /// <summary>
    /// 状態を変える。今と同じなら何もしない。<paramref name="equipment"/> は登録済み（追跡中）の設備を渡す
    /// （新しく登録する設備の状態は変化ではないので、ここを通さず代入する）
    /// </summary>
    public async Task ChangeAsync(
        Equipment equipment, EquipmentStatus to, EquipmentStatusChangeSource source, CancellationToken ct)
    {
        if (equipment.Status == to)
        {
            return;
        }
        var from = equipment.Status;
        equipment.Status = to;
        await webhooks.EnqueueAsync(WebhookEventTypes.EquipmentStatusChanged,
            // 送る文は保存される値なので訳さない（区分は原文の表示名）
            $"設備 {equipment.AssetNo} の状態が「{EnumLabels.OriginalOf(from)}」から「{EnumLabels.OriginalOf(to)}」になりました。",
            new EquipmentStatusChangedData(equipment.AssetNo, from, to, source), ct);
    }
}
