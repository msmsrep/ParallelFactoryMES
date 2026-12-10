namespace MesApp.Core.Contracts.Integration;

/// <summary>
/// 連携API の「書き換わる行を、変わった順に続きから読む」一覧（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md）。
/// 製造指図・作業指示のように後から状態や数が変わる行は、ID の昇順では変化を拾えないので、
/// 最後に変わった時刻と ID の順に返す。呼び出し側は <see cref="NextUpdatedSince"/> と <see cref="NextAfterId"/> を
/// 組で覚え、次は <c>updatedSince</c>・<c>afterId</c> に渡す。<see cref="HasMore"/> が true なら、すぐ続けて読める。
/// <para>
/// 同じ行は変わるたびに出直す（受け側は番号で上書きする）。長いトランザクションが後から確定すると、
/// その変更が前回の位置より前の時刻で現れることがあるので、受け側は時々数分戻して読み直す
/// </para>
/// </summary>
/// <param name="NextUpdatedSince">次に <c>updatedSince</c> へ渡す値（0件なら渡した値のまま）</param>
/// <param name="NextAfterId">次に <c>afterId</c> へ渡す値（同じ時刻の行のうち、どこまで読んだか）</param>
public record IntegrationChangeFeed<T>(List<T> Items, DateTimeOffset NextUpdatedSince, long NextAfterId, bool HasMore);

/// <summary>
/// 製造指図（A-20。関連アプリ APS が指図と状態を取り込むための形）。品目・元指図はコード・番号で返し、
/// 区分・状態は列挙の名前（英語）。内部ID は続きを読む位置（<paramref name="Id"/>）にしか使わない
/// </summary>
/// <param name="Id">続きを読む位置（<c>afterId</c>）</param>
/// <param name="OrderType">指図区分（Normal / Spot / Rework）</param>
/// <param name="SourceOrderNo">元指図の番号（リワーク指図のときだけ）</param>
/// <param name="Status">状態（Draft / Approved / Released / Completed / Canceled）</param>
/// <param name="ReleasedAt">工程展開した日時。展開日時を記録する前（MES v1.1.3 以前）に展開した指図は null</param>
/// <param name="CompletedAt">完了した日時。記録する前に完了した指図は null</param>
/// <param name="CanceledAt">取り消した日時。記録する前に取り消した指図は null</param>
/// <param name="UpdatedAt">最後に変わった時刻（続きを読む位置。<c>updatedSince</c>）</param>
public record ManufacturingOrderFeedItem(
    long Id,
    string OrderNo,
    string ProductCode,
    decimal Quantity,
    DateOnly? DueDate,
    string OrderType,
    string? SourceOrderNo,
    string Status,
    string? OutputLotNumber,
    string? Note,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? ReleasedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 作業指示（B-10-20 差立・B-40-10 実績。関連アプリ APS が着手済み・差立済みの作業を固定し、残数量を出すための形）。
/// 品目・工程・作業区・設備はコード・番号で返し、状態は列挙の名前（英語）。内部ID は続きを読む位置（<paramref name="Id"/>）にしか使わない
/// </summary>
/// <param name="Id">続きを読む位置（<c>afterId</c>）</param>
/// <param name="Sequence">工程順序（工順）</param>
/// <param name="WorkCenterCode">作業区（展開時に工順から固定した値）</param>
/// <param name="EquipmentAssetNo">差立で割り当てた設備の資産番号</param>
/// <param name="DispatchOrder">差立の着手順</param>
/// <param name="Status">状態（Created / Dispatched / Started / Completed / Approved / Canceled）</param>
/// <param name="StartedAt">最初に着手した日時（状態履歴から）</param>
/// <param name="CompletedAt">最後に完了した日時（状態履歴から）</param>
/// <param name="GoodQuantity">良品数の累計（訂正後の今の値）</param>
/// <param name="DefectQuantity">不良数の累計</param>
/// <param name="ScrapQuantity">廃棄数の累計</param>
/// <param name="ReworkQuantity">手直し数の累計</param>
/// <param name="UpdatedAt">最後に変わった時刻（続きを読む位置。<c>updatedSince</c>）</param>
public record WorkOrderFeedItem(
    long Id,
    string WorkOrderNo,
    string OrderNo,
    string OrderType,
    int Sequence,
    string ProductCode,
    string ProcessCode,
    string? WorkCenterCode,
    string? EquipmentAssetNo,
    int? DispatchOrder,
    string Status,
    decimal PlannedQuantity,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    decimal GoodQuantity,
    decimal DefectQuantity,
    decimal ScrapQuantity,
    decimal ReworkQuantity,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
