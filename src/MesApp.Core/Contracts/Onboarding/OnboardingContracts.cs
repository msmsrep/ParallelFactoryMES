using System.ComponentModel.DataAnnotations;
using MesApp.Core.Onboarding;

namespace MesApp.Core.Contracts.Onboarding;

/// <summary>使う機能の選択（Spec.md 3.8 導入ナビ）</summary>
/// <param name="IsSelected">選んだことがあるか。false なら未選択で、画面は全部の機能を出す</param>
/// <param name="Features">選んだ機能のキー（定義の順。未選択なら空）</param>
public record OnboardingSelectionResponse(bool IsSelected, List<string> Features);

/// <summary>使う機能の選択の保存。base（製造の実績）は必ず含める</summary>
public record SaveOnboardingSelectionRequest([Required] List<string> Features);

/// <summary>導入の進み具合（Spec.md 3.8 導入ナビ）。文言は <see cref="OnboardingCatalog"/> をキーで引く</summary>
/// <param name="IsSelected">機能を選んであるか。false なら base の手順だけを返す</param>
/// <param name="Steps">選んだ機能の手順（進める順）</param>
public record OnboardingProgressResponse(bool IsSelected, List<OnboardingStepProgress> Steps);

/// <param name="Key">手順のキー</param>
/// <param name="Status">進み具合</param>
/// <param name="Checks">「確認」。該当するものだけを返す（あっても完了は妨げない）</param>
public record OnboardingStepProgress(string Key, OnboardingStepStatus Status, List<OnboardingCheckResult> Checks);

/// <param name="Key">「確認」のキー</param>
/// <param name="Total">該当する件数の総数</param>
/// <param name="Items">該当するものの先頭10件（コード順）。名前を挙げない確認では空</param>
public record OnboardingCheckResult(string Key, int Total, List<OnboardingCheckItem> Items);

/// <param name="Code">品目・工程のコード、または指図・作業指示の番号</param>
/// <param name="Name">名前（指図は品目名、作業指示は工程名）</param>
/// <param name="RelatedCode">関係するコード（部材は親品目、工程は必要なスキル、作業指示は指図の番号）</param>
public record OnboardingCheckItem(string Code, string Name, string? RelatedCode = null);
