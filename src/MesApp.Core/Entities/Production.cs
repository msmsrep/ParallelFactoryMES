namespace MesApp.Core.Entities;

/// <summary>製造指図（Spec.md 5.2 ManufacturingOrder。A-20、B-70-10）</summary>
public class ManufacturingOrder
{
    public int Id { get; set; }

    /// <summary>指図番号（一意。自動採番：MOyyyyMMdd-連番）</summary>
    public string OrderNo { get; set; } = string.Empty;

    public int ProductId { get; set; }
    public Product? Product { get; set; }

    public decimal Quantity { get; set; }

    /// <summary>納期</summary>
    public DateOnly? DueDate { get; set; }

    public ManufacturingOrderType OrderType { get; set; } = ManufacturingOrderType.Normal;

    public ManufacturingOrderStatus Status { get; set; } = ManufacturingOrderStatus.Draft;

    /// <summary>承認者（A-20-20-01）</summary>
    public string? ApprovedByUserId { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }

    /// <summary>工程展開した日時（B-10-10-01）。改訂166より前に展開した指図は null</summary>
    public DateTimeOffset? ReleasedAt { get; set; }

    /// <summary>完了した日時。改訂166より前に完了した指図は null</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>取り消した日時。改訂166より前に取り消した指図は null</summary>
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>元指図（リワーク指図のみ。B-70-10）</summary>
    public int? SourceOrderId { get; set; }
    public ManufacturingOrder? SourceOrder { get; set; }

    /// <summary>産出ロット（工程展開時に採番。B-10-10-05）</summary>
    public int? OutputLotId { get; set; }
    public Lot? OutputLot { get; set; }

    /// <summary>備考（変更理由・突発指図の経緯など）</summary>
    public string? Note { get; set; }

    public string? CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 最後に変わった時刻の UTC のティック（連携APIのフィードで続きから読む位置。<see cref="UpdatedAt"/> と同じ時点）。
    /// SQLite は <see cref="DateTimeOffset"/> の大小を SQL で比べられないので、整数で持って DB 側で並べる。
    /// 改訂166より前から変わっていない行は 0（最初の読み込みで先頭に出る）
    /// </summary>
    public long ChangeStamp { get; set; } = DateTimeOffset.UtcNow.UtcTicks;

    /// <summary>変わったことを記録する（<see cref="UpdatedAt"/> と <see cref="ChangeStamp"/> をそろえて進める）</summary>
    public void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        ChangeStamp = now.UtcTicks;
    }

    public List<WorkOrder> WorkOrders { get; set; } = [];

    /// <summary>予定材料（展開時にMBOMから確定。Spec.md 5.7）</summary>
    public List<ManufacturingOrderMaterial> Materials { get; set; } = [];
}

/// <summary>
/// 指図の予定材料（Spec.md 5.2 ManufacturingOrderMaterial。A-40-10、B-30-20）。
/// <para>
/// MBOMは改訂され上書きされるため、指図展開時点の構成をここへ写して固定する。
/// 部材投入の照合（B-30-20-01）とバックフラッシュ（B-40-10-09）はこの予定材料を基準にし、
/// 仕掛中の指図が途中のMBOM改訂に影響されないようにする。
/// </para>
/// </summary>
public class ManufacturingOrderMaterial
{
    public int Id { get; set; }

    public int ManufacturingOrderId { get; set; }
    public ManufacturingOrder? ManufacturingOrder { get; set; }

    /// <summary>部材の品目</summary>
    public int ChildProductId { get; set; }
    public Product? ChildProduct { get; set; }

    /// <summary>親1単位あたりの必要数量（展開時点のMBOMの値）</summary>
    public decimal QuantityPer { get; set; }

    /// <summary>予定数量（＝原単位 × 指図数量）</summary>
    public decimal PlannedQuantity { get; set; }

    /// <summary>代替部品グループ（展開時点のMBOMの値。同一グループ内は代替可）</summary>
    public string? AlternativeGroup { get; set; }

    /// <summary>代替部品か（展開時点のMBOMの値。投入時に理由の記録を求める）</summary>
    public bool IsAlternative { get; set; }

    /// <summary>
    /// この部材を消費する工程順序（展開時点のMBOMの値。未設定の行は展開時に最終工程へ解決して入れる）。
    /// バックフラッシュはこの工程の作業指示でだけ消費する。
    /// null は本項目の追加前に展開した指図で、最終工程で消費したものとして扱う
    /// </summary>
    public int? RoutingSequence { get; set; }
}

/// <summary>作業指示（Spec.md 5.2 WorkOrder。製造指図×工程。B-10）</summary>
public class WorkOrder
{
    public int Id { get; set; }

    /// <summary>指示番号（一意。指図番号-工程順序）</summary>
    public string WorkOrderNo { get; set; } = string.Empty;

    public int ManufacturingOrderId { get; set; }
    public ManufacturingOrder? ManufacturingOrder { get; set; }

    public int ProductId { get; set; }
    public Product? Product { get; set; }

    public int ProcessId { get; set; }
    public ProcessMaster? Process { get; set; }

    /// <summary>展開元の工順順序</summary>
    public int RoutingSequence { get; set; }

    public decimal PlannedQuantity { get; set; }

    // ---- 工順（BOP）のスナップショット（指図展開時点で固定。Spec.md 5.7）----
    // 工順マスタは改訂され上書きされるため、仕掛中・完了済みの指図が
    // 「当時どの条件で作れと指示されたか」を後から説明できるようここへ写す

    /// <summary>
    /// この工程を行う作業区（展開時点の工順の値。差立前でも決まるため進捗の集計軸に使える）
    /// </summary>
    public int? WorkCenterId { get; set; }
    public WorkCenter? WorkCenter { get; set; }

    /// <summary>標準作業時間（分。展開時点の工順の値）</summary>
    public decimal StandardWorkMinutes { get; set; }

    /// <summary>標準段取り時間（分。展開時点の工順の値）</summary>
    public decimal StandardSetupMinutes { get; set; }

    /// <summary>必要スキル（展開時点の工順の値。差立のスキル照合 F-20-30-01 はこれを使う）</summary>
    public int? RequiredSkillId { get; set; }
    public SkillMaster? RequiredSkill { get; set; }

    /// <summary>工程管理項目（温度・回転数など記録すべき製造条件の定義。展開時点の工順の値）</summary>
    public string? ControlItems { get; set; }

    /// <summary>工程・段取りで実施するチェックリスト（展開時点の工順の値）</summary>
    public int? RoutingChecklistId { get; set; }
    public Checklist? RoutingChecklist { get; set; }

    /// <summary>作業手順書（SOP。展開時点の工順の値。B-10-30-03）</summary>
    public int? WorkProcedureId { get; set; }
    public WorkProcedure? WorkProcedure { get; set; }

    /// <summary>
    /// 展開時点の手順書の版数。
    /// <para>
    /// 手順の本文は写さず、版数だけを固定する。安全上の訂正のように
    /// 改訂した手順は仕掛中の作業指示にも届くべきで、表示は常にマスタの現在値を使う。
    /// 版数を残しておけば「計画時から改訂されたか」を作業者と監査に示せる。
    /// 製造条件（<see cref="WorkOrderControlItem"/>）が本文ごと固定するのは、
    /// 逸脱の判定基準が後から変わってはいけないためで、手順書とは前提が違う。
    /// </para>
    /// </summary>
    public int? WorkProcedureVersion { get; set; }

    /// <summary>
    /// 工程管理項目の指示（展開時点のマスタのスナップショット。B-30-30-04）。
    /// 実績の逸脱判定はこれを基準にする
    /// </summary>
    public List<WorkOrderControlItem> ControlItemSnapshots { get; set; } = [];

    /// <summary>着手順（差立で設定。B-10-20-03。初期リリースでは順序強制はしない：Spec.md 3.9）</summary>
    public int? DispatchOrder { get; set; }

    /// <summary>割当作業者（B-10-20-01。スキル照合 F-20-30-01 済み）</summary>
    public string? AssignedUserId { get; set; }
    public AppUser? AssignedUser { get; set; }

    /// <summary>割当設備（B-10-20-02）</summary>
    public int? AssignedEquipmentId { get; set; }
    public Equipment? AssignedEquipment { get; set; }

    public WorkOrderStatus Status { get; set; } = WorkOrderStatus.Created;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 最後に変わった時刻の UTC のティック（連携APIの作業指示のフィードで続きから読む位置。docs-dev/ApsIntegrationTasks.md APSI-03）。
    /// 状態・差立（設備・着手順・作業者）・実績の記録と訂正（良品・不良・廃棄の累計）で進める。
    /// 改訂167より前から変わっていない行は 0（最初の読み込みで先頭に出る）
    /// </summary>
    public long ChangeStamp { get; set; } = DateTimeOffset.UtcNow.UtcTicks;

    /// <summary>変わったことを記録する（フィードの位置を進める）</summary>
    public void Touch(DateTimeOffset now) => ChangeStamp = now.UtcTicks;
}

/// <summary>
/// 作業指示の状態履歴（Spec.md 5.2 WorkOrderStatusHistory）。
/// 作業指示の状態は現在値しか持たないため、配布・着手・完了・承認・取消の遷移を
/// 業務履歴として残し、工程進捗と製造記録を後から説明できるようにする
/// （ロット状態履歴（5.3 LotStatusHistory）と同じ方針）。
/// </summary>
public class WorkOrderStatusHistory
{
    public int Id { get; set; }

    public int WorkOrderId { get; set; }
    public WorkOrder? WorkOrder { get; set; }

    public WorkOrderStatus FromStatus { get; set; }

    public WorkOrderStatus ToStatus { get; set; }

    public WorkOrderStatusChangeSource Source { get; set; }

    /// <summary>備考（取消理由など）</summary>
    public string? Note { get; set; }

    public string? ChangedByUserId { get; set; }
    public AppUser? ChangedBy { get; set; }

    public DateTimeOffset ChangedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>ロット（Spec.md 5.3 Lot。Phase 2では産出ロット採番 B-10-10-05 のために先行導入）</summary>
public class Lot
{
    public int Id { get; set; }

    /// <summary>ロット番号（一意。自動採番：品目コード-製造日-連番、または手入力）</summary>
    public string LotNumber { get; set; } = string.Empty;

    public int ProductId { get; set; }
    public Product? Product { get; set; }

    /// <summary>初期数量（生産ロットは実績計上時に確定。採番時点では0）</summary>
    public decimal InitialQuantity { get; set; }

    public LotOriginType OriginType { get; set; }

    /// <summary>生成元作業指示（生産ロットのみ。完成実績計上時に設定：Phase 3）</summary>
    public int? SourceWorkOrderId { get; set; }
    public WorkOrder? SourceWorkOrder { get; set; }

    /// <summary>製造日/受入日（業務日付）</summary>
    public DateOnly? ManufacturedOn { get; set; }

    /// <summary>有効期限</summary>
    public DateOnly? ExpiresOn { get; set; }

    public LotStockStatus StockStatus { get; set; } = LotStockStatus.Normal;

    /// <summary>グレード（検査結果により出荷先・品目が変わる製品の管理。C-60-10-01）</summary>
    public string? Grade { get; set; }

    /// <summary>
    /// 親ロット（分割・振替の直接の由来。表示用の簡易参照であり、
    /// 追跡の正は <see cref="LotGenealogy"/>（統合のように親が複数になる関係も表現できる）
    /// </summary>
    public int? ParentLotId { get; set; }
    public Lot? ParentLot { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// ロット系譜（Spec.md 5.3 LotGenealogy。D-10-30-05〜07 分割・統合・振替）。
/// トレーサビリティ（H-30-10）で前方・後方どちらにも辿れるよう、由来元（親）と由来先（子）の
/// 関係を1レコード＝1関係で残す。統合のように親が複数になる関係も表現できる。
/// </summary>
public class LotGenealogy
{
    public int Id { get; set; }

    /// <summary>由来元ロット（分割元・振替元・統合元）</summary>
    public int ParentLotId { get; set; }
    public Lot? ParentLot { get; set; }

    /// <summary>由来先ロット（分割先・振替先・統合先）</summary>
    public int ChildLotId { get; set; }
    public Lot? ChildLot { get; set; }

    public LotRelationType RelationType { get; set; }

    /// <summary>関係が成立した数量</summary>
    public decimal Quantity { get; set; }

    public string? PerformedByUserId { get; set; }

    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// ロット状態履歴（Spec.md 5.3 LotStatusHistory）。
/// 在庫ステータスは現在状態しか持たないため、保留・解除などの判断を後から説明できるよう
/// 遷移を業務履歴として残す（誰が・いつ・なぜ止め、どの判断で解除したか）。
/// </summary>
public class LotStatusHistory
{
    public int Id { get; set; }

    public int LotId { get; set; }
    public Lot? Lot { get; set; }

    public LotStockStatus FromStatus { get; set; }

    public LotStockStatus ToStatus { get; set; }

    public LotStatusChangeSource Source { get; set; }

    /// <summary>理由（保留理由・解除理由など）</summary>
    public string? Reason { get; set; }

    /// <summary>契機となった検査指示（検査由来の場合）</summary>
    public int? InspectionOrderId { get; set; }

    /// <summary>契機となった不適合（不適合由来の場合）</summary>
    public int? NonconformanceReportId { get; set; }

    public string? ChangedByUserId { get; set; }

    public DateTimeOffset ChangedAt { get; set; } = DateTimeOffset.UtcNow;
}
/// <summary>
/// 作業指示の工程管理項目（Spec.md 5.2 WorkOrderControlItem。B-30-30-04）。
/// 指図展開時点の工程管理項目マスタを写したもの。
/// <para>
/// 検査指示の基準スナップショット（<see cref="InspectionOrderItem"/>）と同じ考え方。
/// マスタは改訂され上書きされるため、実績の逸脱判定は**当時どの条件で作れと指示されたか**を
/// 基準にしないと、後から見たときに判定が変わってしまう。
/// </para>
/// </summary>
public class WorkOrderControlItem
{
    public int Id { get; set; }

    public int WorkOrderId { get; set; }
    public WorkOrder? WorkOrder { get; set; }

    /// <summary>元の工程管理項目（マスタが消えても実績は残るため参照は任意）</summary>
    public int? ControlItemId { get; set; }
    public ControlItem? ControlItem { get; set; }

    // ---- 展開時点のスナップショット ----

    public string ItemCode { get; set; } = string.Empty;

    public string ItemName { get; set; } = string.Empty;

    public string? Unit { get; set; }

    /// <summary>展開時点のマスタ版数</summary>
    public int ItemVersion { get; set; }

    /// <summary>指示値（レシピ上の狙い値）</summary>
    public decimal? TargetValue { get; set; }

    public decimal? LowerLimit { get; set; }

    public decimal? UpperLimit { get; set; }
}

