using MesApp.Core.Localization;

namespace MesApp.Core.Onboarding;

/// <summary>
/// 導入ナビの定義（機能・ひな形・手順。Spec.md 3.8。docs-dev/OnboardingTasks.md）。
/// API の判定・画面・メニュー・公開ガイドが同じ定義を使うため Core に置く。
/// <para>
/// 選択は案内であって権限ではない。選ばなかった機能もメニューから隠すだけで、業務ルールと API は変わらない。
/// </para>
/// <para>
/// 文言は日本語の原文で書き、英語の訳を <c>CoreText.en.resx</c> に原文をキーにして持つ（出すときは <see cref="Text"/> を通す）。
/// リフレクションを使わず表で持つのは、Release の Blazor WASM がこのアセンブリをトリミングするため。
/// </para>
/// </summary>
public static class OnboardingCatalog
{
    /// <summary>必ず含める機能（製造の実績）</summary>
    public const string Base = "base";
    public const string Materials = "materials";
    public const string Inspection = "inspection";
    public const string Shipping = "shipping";
    public const string Dispatch = "dispatch";
    public const string Maintenance = "maintenance";
    public const string Tools = "tools";
    public const string Planning = "planning";
    public const string Analysis = "analysis";
    public const string Warehouse = "warehouse";
    public const string Integration = "integration";

    /// <summary>
    /// 選んだ機能に関係なく常に出すメニュー（ダッシュボード・導入ナビ・マスタ管理・監査ログ・このアプリについて）
    /// </summary>
    public static IReadOnlyList<string> AlwaysMenus { get; } = ["", "onboarding", "masters", "audit-logs", "about"];

    /// <summary>
    /// 機能の一覧（選択肢に出す順）。1つのメニュー・タブが複数の機能に属してよい。
    /// タブは、登録したものを使う機能に入れる（作業手順書・チェックリストは作業指示の画面で使うので <see cref="Base"/>、
    /// 設備イベントの受信には設備の登録が要るので <see cref="Integration"/> にも設備）。
    /// 工程管理項目と不良理由は実績入力で使うが、品質の記録なので <see cref="Inspection"/> に入れ、最小の構成には出さない
    /// </summary>
    public static IReadOnlyList<OnboardingFeature> Features { get; } =
    [
        new(Base, "製造の実績をつける",
            ["manufacturing-orders", "work-orders", "process-progress"],
            ["products", "processes", "locations", "work-procedures", "checklists", "users"]),
        new(Materials, "材料と在庫を管理する",
            ["receiving", "inventory", "picking", "stocktakes", "traceability"],
            ["products", "locations"]),
        new(Inspection, "検査と不適合を記録する",
            ["inspections", "nonconformances", "quality-analysis"],
            ["inspection", "control-items", "inspection-devices", "defect-reasons"]),
        new(Shipping, "出荷まで管理する",
            ["shipping", "shipment-judgments", "inventory", "picking", "stocktakes", "traceability"],
            ["locations", "users"]),
        new(Dispatch, "人と設備を割り当てる",
            ["dispatch"],
            ["work-centers", "equipments", "skills"]),
        new(Maintenance, "設備の点検・保全をする",
            ["maintenance"],
            ["equipments", "equipment-alarm-codes"]),
        new(Tools, "治工具を管理する",
            ["tool-management"],
            ["tools"]),
        new(Planning, "生産計画と実績を比べる",
            ["production-plans"],
            ["work-centers"]),
        new(Analysis, "作業時間と生産性を見る",
            ["work-time", "productivity"],
            ["products", "work-centers", "shifts"]),
        new(Warehouse, "倉庫の搬送を指示する",
            ["transfer-orders", "warehouse-operations"],
            ["locations"]),
        new(Integration, "ほかのシステムとつなぐ",
            ["actual-csv", "folder-link", "api-keys", "webhooks"],
            ["equipments", "equipment-alarm-codes"]),
    ];

    /// <summary>
    /// メニューのパス → 日々の使い方を説明するユーザーガイドの章（公開ガイドの「小さく始める導入」で使う）
    /// </summary>
    public static IReadOnlyDictionary<string, string> MenuGuides { get; } = new Dictionary<string, string>
    {
        ["manufacturing-orders"] = "production.html",
        ["work-orders"] = "execution.html",
        ["process-progress"] = "execution.html#progress",
        ["receiving"] = "logistics.html#receiving",
        ["inventory"] = "logistics.html#stock-ops",
        ["picking"] = "logistics.html#picking",
        ["stocktakes"] = "logistics.html",
        ["traceability"] = "assurance.html",
        ["inspections"] = "quality.html",
        ["nonconformances"] = "quality.html#nc-action",
        ["quality-analysis"] = "quality.html",
        ["shipping"] = "logistics.html",
        ["shipment-judgments"] = "assurance.html",
        ["dispatch"] = "execution.html",
        ["maintenance"] = "maintenance.html",
        ["tool-management"] = "maintenance.html#tool-management",
        ["production-plans"] = "production.html#plan",
        ["work-time"] = "execution.html#work-time",
        ["productivity"] = "execution.html#productivity",
        ["transfer-orders"] = "logistics.html#transfer",
        ["warehouse-operations"] = "logistics.html#warehouse-operations",
        ["actual-csv"] = "masters.html#actual-csv",
        ["folder-link"] = "integration.html#folder-link",
        ["api-keys"] = "integration.html#api-keys",
        ["webhooks"] = "integration.html#webhooks",
    };

    /// <summary>ひな形</summary>
    public static IReadOnlyList<OnboardingPreset> Presets { get; } =
    [
        new("records", "まず実績だけ", [Base]),
        new("records-stock", "実績と在庫", [Base, Materials]),
        new("receiving-shipping", "受入から出荷まで", [Base, Materials, Inspection, Shipping]),
    ];

    // 「確認」。判定する側（Api の OnboardingService）と画面が同じキーで指す
    public static readonly OnboardingCheck ProductsWithoutRouting =
        new("products-without-routing", "工順の無い製品・半製品");
    public static readonly OnboardingCheck ProcessesWithoutQualifiedUser =
        new("processes-without-qualified-user", "必要なスキルを持つ利用者がいない工程");
    public static readonly OnboardingCheck OnlyAdministrators =
        new("only-administrators", "システム管理者しか登録されていません。日々の作業には、担当に合ったロールの利用者を使ってください。");
    public static readonly OnboardingCheck ProductsWithoutBom =
        new("products-without-bom", "MBOMの無い製品・半製品");
    public static readonly OnboardingCheck MaterialsWithUnknownSequence =
        new("materials-with-unknown-sequence", "消費する工程が工順に無い部材");
    public static readonly OnboardingCheck ProductsWithoutFinalInspection =
        new("products-without-final-inspection", "完成品検査の基準が無い製品");
    public static readonly OnboardingCheck OrdersAwaitingApproval =
        new("orders-awaiting-approval", "承認待ちの製造指図");
    public static readonly OnboardingCheck OrdersAwaitingExpansion =
        new("orders-awaiting-expansion", "工程展開を待っている製造指図");
    public static readonly OnboardingCheck WorkOrdersNotStarted =
        new("work-orders-not-started", "着手していない作業指示");
    public static readonly OnboardingCheck WorkOrdersInProgress =
        new("work-orders-in-progress", "着手したが、実績で完了にしていない作業指示");
    public static readonly OnboardingCheck WorkOrdersAwaitingApproval =
        new("work-orders-awaiting-approval", "完了の承認を待っている作業指示");

    /// <summary>手順の一覧（進める順）</summary>
    public static IReadOnlyList<OnboardingStep> Steps { get; } =
    [
        // ---- 準備 ----
        new("processes", OnboardingStepPhase.Preparation, "工程を登録する",
            "切断・組立・梱包など、工場で行う作業の区切りを登録します。",
            [Base], "masters", "processes", "masters.html"),
        new("products", OnboardingStepPhase.Preparation, "品目を登録する",
            "作っている製品か半製品を1つ登録します。部材は、材料と在庫を管理するときに登録します。",
            [Base], "masters", "products", "masters.html"),
        new("routing", OnboardingStepPhase.Preparation, "工順を登録する",
            "品目の一覧で「MBOM・工順」を押し、「工程を追加」で工程を行う順に並べて「工順を保存」を押します。工順の無い品目は、製造指図を作業指示に展開できません。",
            [Base], "masters", "products", "masters.html#bop",
            Checks: [ProductsWithoutRouting, ProcessesWithoutQualifiedUser]),
        new("materials", OnboardingStepPhase.Preparation, "部材を登録する",
            "製品に使う部材を、品目として種別「部材」で登録します。MBOMと受入で選べるようになります。",
            [Materials], "masters", "products", "masters.html"),
        new("bom", OnboardingStepPhase.Preparation, "MBOMを登録する",
            "品目の一覧で作る品目の「MBOM・工順」を押し、1つ作るのに使う部材と数量を入れて「MBOMを保存」を押します。",
            [Materials], "masters", "products", "masters.html#mbom",
            Checks: [ProductsWithoutBom, MaterialsWithUnknownSequence]),
        new("locations", OnboardingStepPhase.Preparation, "ロケーションを登録する",
            "できあがった製品を置く場所を登録します。在庫を管理しない工場でも、最終工程の実績に入庫先が1つ要ります。",
            [Base], "masters", "locations", "masters.html"),
        new("location-areas", OnboardingStepPhase.Preparation, "ロケーションを区分けする",
            "部材倉庫・工程内・製品倉庫など、搬送元と搬送先になる区分のロケーションを2種類以上登録します。",
            [Warehouse], "masters", "locations", "masters.html"),
        new("users", OnboardingStepPhase.Preparation, "利用者を登録する",
            "作業する人のアカウントを作り、担当に合ったロールを付けます。",
            [Base], "masters", "users", "getting-started.html#add-users",
            Checks: [OnlyAdministrators]),
        new("equipments", OnboardingStepPhase.Preparation, "設備を登録する",
            "作業に割り当てる設備や、点検・保全の対象にする設備を登録します。",
            [Dispatch, Maintenance], "masters", "equipments", "masters.html"),
        new("skills", OnboardingStepPhase.Preparation, "必要ならスキル・資格を登録する",
            "資格のある人だけが行う工程があれば、スキル・資格を登録して、工順と利用者に付けます。無ければ省けます。",
            [Dispatch], "masters", "skills", "masters.html", IsGuidance: true),
        new("inspection-items", OnboardingStepPhase.Preparation, "検査項目・基準を登録する",
            "検査で測る項目と、合格とする範囲を登録します。",
            [Inspection], "masters", "inspection", "masters.html#inspection-items",
            Checks: [ProductsWithoutFinalInspection]),
        new("defect-reasons", OnboardingStepPhase.Preparation, "不良理由を登録する",
            "不良の数を理由別に記録できるように、よくある理由を登録します。",
            [Inspection], "masters", "defect-reasons", "masters.html"),
        new("tools", OnboardingStepPhase.Preparation, "治工具を登録する",
            "金型や切削工具など、使用回数や寿命を管理する治工具を登録します。",
            [Tools], "masters", "tools", "masters.html#tools"),
        new("maintenance-plans", OnboardingStepPhase.Preparation, "保全計画を登録する",
            "設備の点検・保全の予定を登録します。",
            [Maintenance], "maintenance", null, "maintenance.html"),
        new("standard-times", OnboardingStepPhase.Preparation, "工順に標準時間を入れる",
            "実際の作業時間と比べられるように、工順の工程に標準作業時間を入れます。",
            [Analysis], "masters", "products", "masters.html#bop"),
        new("shifts", OnboardingStepPhase.Preparation, "勤務シフトを登録する",
            "昼勤・夜勤などの時間帯を登録します。",
            [Analysis], "masters", "shifts", "masters.html"),
        new("production-plans", OnboardingStepPhase.Preparation, "生産計画を登録する",
            "日ごと・品目ごとに、作る予定の数を登録します。",
            [Planning], "production-plans", null, "production.html#plan"),
        new("shipment-judges", OnboardingStepPhase.Preparation, "出荷判定をする人を決める",
            "出荷には、承認済みの出荷判定が要ります。判定する人に、品質保証かシステム管理者のロールを付けます。",
            [Shipping], "masters", "users", "roles.html"),
        new("reconcile-stock", OnboardingStepPhase.Preparation, "棚卸で在庫を現物と合わせる",
            "これまでの実績で、完成品の在庫が積まれています。使い始める前に棚卸をして、現物の数と合わせます。",
            [Materials, Shipping], "stocktakes", null, "logistics.html", OnlyWhenAddedLater: true),
        new("opening-stock", OnboardingStepPhase.Preparation, "今ある在庫を登録する",
            "手元にある部材を、置き場所ごとに受入で登録します。",
            [Materials], "receiving", null, "logistics.html#receiving", IsGuidance: true),
        new("integration-settings", OnboardingStepPhase.Preparation, "連携の設定をする",
            "つなぐ相手に合わせて、フォルダ連携・APIキー・Webhookのどれを使うかを決めて設定します。",
            [Integration], null, null, "integration.html", IsGuidance: true),
        new("backup", OnboardingStepPhase.Preparation, "バックアップを決める",
            "本番の記録を入れ始める前に、データのバックアップの取り方と置き場所を決めます。",
            [Base], null, null, "database.html#backup", IsGuidance: true),

        // ---- 最初の1件 ----
        new("first-receiving", OnboardingStepPhase.FirstRun, "部材を受け入れる",
            "届いた部材を受入で登録します。在庫が増え、ロットが作られます。",
            [Materials], "receiving", null, "logistics.html#receiving"),
        new("first-order", OnboardingStepPhase.FirstRun, "製造指図を登録する",
            "作る品目と数量を決めて、製造指図を1件登録します。",
            [Base], "manufacturing-orders", null, "production.html"),
        new("first-expansion", OnboardingStepPhase.FirstRun, "製造指図を承認して工程展開する",
            "製造指図の一覧で「詳細」を開き、「承認」、「工程展開」の順に押します。工程ごとの作業指示ができます。",
            [Base], "manufacturing-orders", null, "production.html",
            Checks: [OrdersAwaitingApproval, OrdersAwaitingExpansion]),
        new("first-dispatch", OnboardingStepPhase.FirstRun, "作業指示に人と設備を割り当てる",
            "差立で、作業指示に担当者と設備を割り当てます。",
            [Dispatch], "dispatch", null, "execution.html"),
        new("first-completion", OnboardingStepPhase.FirstRun, "実績を入れて完了を承認する",
            "作業指示の一覧で「実績入力」を開き、着手して、できた数を報告します。最終工程では入庫先も選びます。完了にしたら、同じ画面の一番下の「製造完了承認」を押します。全部の作業指示を承認すると、製造指図が完了します。",
            [Base], "work-orders", null, "execution.html",
            Checks: [WorkOrdersNotStarted, WorkOrdersInProgress, WorkOrdersAwaitingApproval]),
        new("first-inspection", OnboardingStepPhase.FirstRun, "検査して判定する",
            "検査指示を発行し、測った値を入れて、合格か不合格かを判定します。",
            [Inspection], "inspections", null, "quality.html#issue-inspection"),
        new("first-shipment-judgment", OnboardingStepPhase.FirstRun, "出荷判定を承認する",
            "出荷指示を作り、出荷してよいかを判定して承認します。承認済みの判定が無いと出荷できません。",
            [Shipping], "shipment-judgments", null, "assurance.html"),
        new("first-shipping", OnboardingStepPhase.FirstRun, "出荷する",
            "出荷管理で、判定が承認された出荷指示を実行します。",
            [Shipping], "shipping", null, "logistics.html"),
        new("first-transfer", OnboardingStepPhase.FirstRun, "搬送を実行する",
            "搬送指示を作り、運び終えたら実行を記録します。",
            [Warehouse], "transfer-orders", null, "logistics.html#transfer"),
        new("first-work-time", OnboardingStepPhase.FirstRun, "作業時間を記録する",
            "作業にかかった時間を記録します。",
            [Analysis], "work-time", null, "execution.html#work-time"),
        new("first-tool-usage", OnboardingStepPhase.FirstRun, "治工具の利用実績を記録する",
            "使った治工具と、使用回数か使用時間を記録します。",
            [Tools], "tool-management", null, "maintenance.html#tool-management"),
        new("first-maintenance", OnboardingStepPhase.FirstRun, "保全実績を登録する",
            "計画から保全指示を発行し、行った点検・保全の結果を登録します。",
            [Maintenance], "maintenance", null, "maintenance.html"),
    ];

    /// <summary>定義にある機能のキーか</summary>
    public static bool IsFeature(string? key) => Features.Any(f => f.Key == key);

    /// <summary>機能のキーを定義の順に並べる。定義に無いキーと重複は落とす</summary>
    public static List<string> Normalize(IEnumerable<string> keys)
    {
        var set = keys.ToHashSet(StringComparer.Ordinal);
        return [.. Features.Select(f => f.Key).Where(set.Contains)];
    }

    /// <summary>選んだ機能に要る手順（進める順）。後から足したときだけの手順も含む</summary>
    public static IEnumerable<OnboardingStep> StepsFor(IReadOnlyCollection<string> features) =>
        Steps.Where(s => s.Features.Any(features.Contains));

    /// <summary>文言の原文を現在の表示言語へ訳す</summary>
    public static string Text(string original) => EnumLabels.Translate(original);

    /// <summary>定義にある文言の原文すべて（訳の漏れを確かめる用）</summary>
    public static IEnumerable<string> AllTexts() =>
        Features.Select(f => f.Title)
            .Concat(Presets.Select(p => p.Title))
            .Concat(Steps.SelectMany(s => (string[])[s.Title, s.Description, .. (s.Checks ?? []).Select(c => c.Title)]))
            .Distinct();
}
