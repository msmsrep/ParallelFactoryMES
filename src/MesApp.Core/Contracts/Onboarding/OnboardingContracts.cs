using System.ComponentModel.DataAnnotations;
using MesApp.Core.Entities;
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

/// <summary>
/// 登録したマスタの名前が入った「使い方」に要る値（Spec.md 3.8 導入ナビ）。手順の文は画面が組み立てる。
/// 選んでいない機能の値は空で返す（材料＝materials、検査＝inspection）
/// </summary>
/// <param name="Features">使い方に含める機能のキー（定義の順。未選択なら base だけ）</param>
/// <param name="Product">作る品目。製品・半製品が1件も無ければ null</param>
/// <param name="Processes">工順（工程順序の順）。空なら使い方を出せない</param>
/// <param name="Materials">MBOM の部材</param>
/// <param name="FinalInspectionItems">完成品検査の基準の名前</param>
/// <param name="AutoApprovesWorkOrders">全工程の完了で自動承認する設定か（true なら製造完了承認の手順が要らない）</param>
/// <param name="Gaps">この品目に足りないもの</param>
public record OnboardingUsageResponse(
    List<string> Features, OnboardingUsageProduct? Product, List<OnboardingUsageProcess> Processes,
    List<OnboardingUsageMaterial> Materials, List<string> FinalInspectionItems, bool AutoApprovesWorkOrders,
    List<OnboardingUsageGap> Gaps);

public record OnboardingUsageProduct(int Id, string Code, string Name, string Unit, ProductType Type);

/// <param name="RequiredSkill">着手する人に要るスキル・資格の名前</param>
/// <param name="Equipments">この工程で使える設備の名前（代表の設備と候補設備。空なら限定しない）</param>
/// <param name="ControlItems">記録する工程管理項目の名前</param>
/// <param name="InspectionItems">工程内検査の基準の名前</param>
public record OnboardingUsageProcess(
    int Sequence, string Code, string Name, string? RequiredSkill, string? WorkProcedure, string? Checklist,
    List<string> Equipments, List<string> ControlItems, List<string> InspectionItems);

/// <param name="ConsumedAtSequence">消費する工程の工程順序（MBOM で未指定なら最終工程。工順が無ければ null）</param>
/// <param name="ReceivingInspectionItems">受入検査の基準の名前</param>
public record OnboardingUsageMaterial(
    string Code, string Name, string Unit, ProductType Type, decimal QuantityPer, bool IsAlternative,
    int? ConsumedAtSequence, List<string> ReceivingInspectionItems);

/// <summary>足りないもの。何をどこで登録するかは、導入の手順の定義（<see cref="OnboardingCatalog.Steps"/>）をキーで引く</summary>
/// <param name="StepKey">手順のキー</param>
/// <param name="Check">名前を挙げられるときの「確認」。手順の全部が足りないときは null</param>
public record OnboardingUsageGap(string StepKey, OnboardingCheckResult? Check);
