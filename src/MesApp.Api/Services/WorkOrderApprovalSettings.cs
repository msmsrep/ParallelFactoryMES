namespace MesApp.Api.Services;

/// <summary>
/// 作業指示の製造完了承認（B-40-10-10）の設定（Spec.md 3.2）。設定 <c>Execution:AutoApproveWorkOrders</c> を起動時に一度だけ読む（変更には再起動が要る）。
/// </summary>
/// <remarks>
/// true にすると、指図の作業指示が取消を除いてすべて完了になった実績の記録で、完了の作業指示をまとめて承認し、指図を完了にする。
/// 承認待ちで指図の完了が遅れる工場向け。既定は false（今までどおり人が承認する）。
/// 対象は作業指示の承認だけで、品質の承認（不適合・特採・出荷判定）は自動にしない。
/// 承認した作業指示には実績を追記できなくなるので、分割報告の途中で全工程が一度完了になる運用には向かない。
/// </remarks>
public class WorkOrderApprovalSettings(IConfiguration configuration)
{
    public const string AutoApproveKey = "Execution:AutoApproveWorkOrders";

    /// <summary>全工程の完了で作業指示を自動で承認するか</summary>
    public bool AutoApprove { get; } = configuration.GetValue(AutoApproveKey, false);
}
