namespace MesApp.Core.Entities;

/// <summary>
/// 導入ナビで選んだ機能（Spec.md 5.1 OnboardingSelection。docs-dev/OnboardingTasks.md ONB-01）。1機能1行。
/// <para>
/// 必須の機能（base）を必ず含めて保存するので、0行なら未選択と分かる。
/// 選択は案内であって権限ではない。API の権限と業務の判定はこの表を見ない。
/// </para>
/// </summary>
public class OnboardingSelection
{
    /// <summary>機能のキー（<c>OnboardingCatalog</c>）。定義に無いキーの行は読むときに無視する</summary>
    public string FeatureKey { get; set; } = string.Empty;

    /// <summary>
    /// 選んだ日時。選び直しても、選んだままの機能の日時は変えない
    /// （実績だけで始めて後から在庫を足した工場に、棚卸の手順を出すため）
    /// </summary>
    public DateTimeOffset SelectedAt { get; set; }
}
