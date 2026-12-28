namespace MesApp.Core.Onboarding;

/// <summary>導入の手順の段階（導入ナビ。docs-dev/OnboardingTasks.md）</summary>
public enum OnboardingStepPhase
{
    /// <summary>準備（マスタの登録・設定）</summary>
    Preparation,
    /// <summary>最初の1件（指図の登録から完了まで。機能ごとの最初の記録を含む）</summary>
    FirstRun,
}

/// <summary>導入の手順の進み具合。保存せず、登録データから毎回判定する</summary>
public enum OnboardingStepStatus
{
    /// <summary>未完了</summary>
    Incomplete,
    /// <summary>完了（最初の1件を通せる最低限がそろった）</summary>
    Completed,
    /// <summary>案内（登録データからは分からないので、完了の印を付けない）</summary>
    Guidance,
}

/// <summary>工場が使うかどうかを選ぶ機能の単位</summary>
/// <param name="Key">機能のキー（DB・公開ガイドの URL に入るので変えない）</param>
/// <param name="Title">選択肢の文言（原文）</param>
/// <param name="Menus">この機能で使うメニューのパス（先頭の / を付けない。<c>NavMenu.razor</c> の href と同じ形）</param>
/// <param name="MasterTabs">この機能で使うマスタ管理のタブ（<c>MastersPage.razor</c> のタブのキー）</param>
public sealed record OnboardingFeature(
    string Key, string Title, IReadOnlyList<string> Menus, IReadOnlyList<string> MasterTabs);

/// <summary>機能の組み合わせのひな形。選んだ後に足し引きできる</summary>
public sealed record OnboardingPreset(string Key, string Title, IReadOnlyList<string> Features);

/// <summary>手順の「確認」。完了を妨げないが、名前を挙げて知らせること</summary>
public sealed record OnboardingCheck(string Key, string Title);

/// <summary>導入の手順</summary>
/// <param name="Key">手順のキー</param>
/// <param name="Phase">段階</param>
/// <param name="Title">手順の名前（原文）</param>
/// <param name="Description">何をするか（原文）</param>
/// <param name="Features">この手順が要る機能。どれか1つを選べば出す</param>
/// <param name="Path">登録する画面のパス（アプリの画面で行わない手順は null）</param>
/// <param name="MasterTab">マスタ管理で開くタブ（<paramref name="Path"/> が <c>masters</c> のときだけ）</param>
/// <param name="Guide">ユーザーガイドの章（日英で同じ。例 <c>masters.html#bop</c>）</param>
/// <param name="IsGuidance">登録データから判定できない「案内」か</param>
/// <param name="OnlyWhenAddedLater">
/// 実績だけで始めた後に機能を足したときだけ出すか。それまでに積まれた在庫が現物とずれているため、合わせてから使い始める
/// </param>
/// <param name="Checks">この手順で挙げる「確認」</param>
public sealed record OnboardingStep(
    string Key, OnboardingStepPhase Phase, string Title, string Description,
    IReadOnlyList<string> Features, string? Path, string? MasterTab, string Guide,
    bool IsGuidance = false, bool OnlyWhenAddedLater = false, IReadOnlyList<OnboardingCheck>? Checks = null);
