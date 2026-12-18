# APS 連携の口（APS spec.md 7.3 の 7 つ） バックログ

関連アプリ Parallel Factory APS（別リポジトリ `Parallel-Factory-APS`、非公開）が、MES にあるものとして作る 7 つの口を MES に足す。
APS の `spec.md` 7.3 が出所。APS は計画を立てて MES の生産計画（A-30-10-01）・製造指図（A-20）・差立（B-10-20）へ渡し、
MES の指図・作業指示・設備の状態を読んで再計画する。MES は計画を立てない方針（Spec.md 3.1）のまま、**受け取る口と読ませる口だけ**を足す。

1カード＝1セッションで進める（`Orchestration.md` §4.1）。カードの間はセッションをクリアし、次へ進む前に前のカードをコミットする。
新しいセッションでは「`docs-dev/ApsIntegrationTasks.md` の APSI-0x を実行して」とだけ頼めば着手できるように書いてある。
**着手時にカードの「変更ファイルの想定」を確かめ、完了時に実際の件数と突き合わせる**（DoD 5）。
INT・EQE・WHK では想定が毎回少なすぎた（訳の resx・CodeMap・ガイド日英・OpenAPI・約束の基準ファイル）。今回の想定はそれを見込んで書いてある。

## 背景

- **互換の約束**（Spec.md 3.8「連携APIの仕様書と互換の約束」）：v1 の中では項目と口を足すだけ。消す・名前や意味を変えるなら v2。CSV の列は「CSVの列の約束」、Webhook の本文は `WebhookContract.v1.json`。
  6 つはすべて「足す」で済む形にする（既存の口・列・本文の形は変えない）。
- 既存の口のうち使えるもの：
  - フィードの見本：`Integration/ProductionResultsController.cs`（`afterId` の続きから ID 昇順、`IntegrationFeed<T>`＝`nextAfterId`・`hasMore`、`limit` 既定500・上限5,000、内部 ID は位置にだけ使う、区分・状態は列挙の名前）
  - `Idempotency-Key`：`Services/IdempotencyService.cs`
  - 差立の判定：`Services/WorkOrderDispatchService.cs`（状態・候補設備・設備状態・スキル照合）
  - 生産計画の CSV 取込：`MasterCsvService.Import.cs` の `ImportProductionPlansAsync`（キーで上書き。行を消す手段は無い）
  - Webhook：`WebhookPublisher.EnqueueAsync`（状態を変えるサービスの中で、`SaveChanges` の前に積む）
- 足りないもの（このバックログで作る）：
  - 製造指図・作業指示は**書き換わる行**なので、ID 昇順の `afterId` だけでは変化を拾えない。作業指示には `UpdatedAt` が無い
  - 製造指図に展開・完了・取消の日時が無い（承認日時 `ApprovedAt` だけある）
  - 作業指示ごとの良品・不良・廃棄の累計を返す口が無い（生産実績のフィードを足し上げれば出せるが、APS に訂正の追跡を負わせたくない）
  - 生産計画を**期間で丸ごと置き換える**口が無い（CSV はキーで上書きだけ）
  - `manufacturing-order.status-changed` は完了・取消だけ（WHK-03 の決定）。設備マスタの状態の変化の通知が無い（`equipment.stopped` は稼働履歴の停止区間の知らせ）
  - 製造指図一覧に CSV 出力が無い

## 進み具合

| カード | 状態 |
|:--|:--|
| APSI-01 製造指図一覧の状態つき CSV 出力（7.3 の 6） | 完了（2026-12-10。Spec.md 改訂165） |
| APSI-02 製造指図のフィード（7.3 の 1） | 完了（2026-12-10。Spec.md 改訂166） |
| APSI-03 作業指示のフィード（7.3 の 2） | 完了（2026-12-10。Spec.md 改訂167） |
| APSI-04 差立の受け口（7.3 の 3） | 完了（2026-12-10。Spec.md 改訂168） |
| APSI-05 生産計画の期間置換（7.3 の 4） | 完了（2026-12-10。Spec.md 改訂169） |
| APSI-06 Webhook の追加（7.3 の 5） | 完了（2026-12-10。Spec.md 改訂170） |
| APSI-07 利用者の確認（7.3 の 7） | 完了（2026-12-17。Spec.md 改訂175） |

## 決定事項（2026-12-10 確定。推奨案のまま）

| 論点 | 案 | 理由 |
|:--|:--|:--|
| 書き換わる行のフィードの位置 | **`(UpdatedAt, Id)` の昇順**で読む。問い合わせは `updatedSince`（その時刻**以降**）＋同時刻の続きを指す `afterId`。応答は `IntegrationFeed` に `nextUpdatedSince` を足した形（`nextAfterId`・`hasMore` はそのまま）。APS spec の「`afterId` または `updatedSince`」はこの組で満たす | ID 昇順では更新を拾えない。日時だけでは同時刻の行で止まる。生産実績のフィードと同じ「続きから読む」使い方にそろう |
| 遅れて確定するトランザクション | **受け側が少し巻き戻して読み直す**（ガイドで「前回の `nextUpdatedSince` から数分戻して読み、番号で重複を捨てる」と求める）。MES は全体の通し番号を持たない | `UpdatedAt` は確定の前に入れるので、長いトランザクション（実績CSV）が後から確定すると読み飛ばし得る。通し番号を採番テーブル1行で払うと全書き込みがその行で直列になる。APS は 5 分ごとの読み込みと番号での上書き取込なので、巻き戻しは安い |
| 作業指示の `UpdatedAt` | 列を足し（3プロバイダー）、**状態・差立・実績の記録・実績の訂正を行うサービスで明示的に**更新する。`SaveChanges` の傍受はしない | WHK の決定（発行を傍受で作らない）と同じ考え方。累計が変わる経路（記録・訂正）でも更新しないと APS が残数量を取りこぼす |
| 製造指図の展開・完了・取消の日時 | `ReleasedAt`・`CompletedAt`・`CanceledAt`（null 可）を足し、`ManufacturingOrderService` で入れる。**既存の行は埋めない**（null＝記録前） | 監査ログや作業指示の作成日時から推定すると値の意味が曖昧になる。マイグレーションに生SQLを書かない規約もある |
| 作業指示の累計 | 応答の時点で生産実績（訂正後の今の値）を足し上げて返す。取り消した作業指示も返す | 生産実績のフィードと同じく「値は今の値」。APS spec は数の正をこの累計にしている |
| 差立の受け口の単位 | 1件ごとに `WorkOrderDispatchService` を通して採否を返す（全件拒否でも 200。設備イベントの受信と同じ）。`atomic=true` は1件でも拒否なら全件戻す、`dryRun=true` は判定だけで常に戻す。割当作業者は**変えない**（今の値を渡す）。権限は画面の差立と同じ `MesRoleGroups` | 差立ルールを MES に1か所だけ置く（APS spec 7.3「APS は結果を受け取るだけ」）。APS は設備と着手順しか決めない |
| 生産計画の期間置換の範囲 | `from`・`to` は製造日で**両端を含む**（既存の `api/production-plans` の一覧と同じ解釈。着手時に `SearchAsync` で確かめる）。`productCode`・`processCode` で絞れる。本文に範囲・絞り込みの外の行があれば全体を 422 で拒否。削除と取込を1つのトランザクションにし、`dryRun` は戻す | 範囲外の行を黙って取り込むと「出力期間の外には触れない」が崩れる |
| 製造指図の承認・展開の通知 | 同じ種類 `manufacturing-order.status-changed` で**承認・展開も送る**。本文の形は変えない（`ToStatus` に `Approved`・`Released` が来るようになるだけ）。v1 のまま足し、ガイドに「`ToStatus` で絞る」と書く | APS spec がこの名前で受ける。形が変わらないので約束のテストは通る。WHK-03 で「件数が増えるので v1 の約束の変更として扱う」とした点は、改訂履歴とガイドで告知して満たす |
| 設備の状態の通知 | 新しい種類 `equipment.status-changed`（資産番号・変更前後・契機）。設備の状態を変える経路（設備マスタの画面・マスタCSV取込・保全指示の完了）を **`EquipmentStatusService` に集め**、そこで積む | 状態の代入が Controller と保全サービスに散っている。ロット・作業指示と同じく「状態を変える唯一の経路」で積む |
| 製造指図一覧の CSV | 画面の今の絞り込みのまま出す。列は実績CSV `manufacturing-orders` の列 ＋ `Status`（列挙の名前）。`Approve`・`Expand` は空にする（状態は `Status` で表す） | そのまま実績CSVとして取り込み直しても「新規の Draft」で二重登録しないよう、承認・展開の指示は入れない |

## カード

### APSI-01 製造指図一覧の状態つき CSV 出力（7.3 の 6）

**目的**：製造指図画面から、APS v1.0 が取り込める CSV（`manufacturing-orders` の列 ＋ `Status`）を出せる。

- `GET api/manufacturing-orders/csv`（一覧と同じ絞り込み。参照の権限は一覧と同じ）。列の並びは実績CSV `manufacturing-orders` の列定義から作り、末尾に `Status`
- 画面 `ManufacturingOrders.razor` に「CSV出力」ボタン（生産計画画面の出力と同じ作り）
- 列の約束：これは**出力**なので `CsvContract.v1.json` の対象外だが、APS が読む約束なので列名を定数で持ち、テストで並びを固定する

**変更ファイルの想定（約8）**：`ManufacturingOrdersController.cs`、`ManufacturingOrders.razor`、`UiText.en.resx`、`ApiText.en.resx`（要れば）、`ProductionTests.cs`、Spec.md、ガイド日英（製造指図の節）

**受入基準**：出力した CSV の列が実績CSVの列＋`Status` の順／状態の値が列挙の名前／絞り込みが一覧と一致／`I18nCheck`・`GuideEnCheck -Strict` が通る

**実施メモ（2026-12-10）**：変更は9ファイル（想定約8）。`ApiText` の訳は要らなかった（新しい応答文言なし）。整形は `ActualCsvService.FormatManufacturingOrdersWithStatus`（列は実績CSVの列定義から作る）。数量は DB によって `10.0` と桁が付くので余分な0を落として出す。`GuideEnCheck -Strict` は着手前から `../demo/` のリンクと Google の確認用ファイルで 1 を返す（このカードの差分では増えていない）。着手時にビルドが NuGet の既知の脆弱性（10.0.15 系・`Microsoft.Bcl.Cryptography` 10.0.2）で止まったので、10.0.16 へ上げる変更を別のコミットにした

### APSI-02 製造指図のフィード（7.3 の 1）

**目的**：`GET api/integration/v1/manufacturing-orders` で、指図の変化を続きから読める。

- 問い合わせ：`updatedSince`・`afterId`・`status`（複数可）・`productCode`・`limit`（既定500・上限5,000）
- 項目：指図番号・品目コード・数量・納期・区分・元指図番号・状態・承認／展開／完了／取消日時・作成／更新日時
- `ManufacturingOrder` に `ReleasedAt`・`CompletedAt`・`CanceledAt` を足す（`./scripts/Migrations.ps1 -Add`）。`ManufacturingOrderService` で入れる。`UpdatedAt` が状態の変わるすべての経路で更新されていることを確かめる（展開・自動完了を含む）
- 共通部品：`(UpdatedAt, Id)` の続きを読む処理と応答の型を、APSI-03 でも使える形にする（実施では `ChangeFeed`・`IntegrationChangeFeed<T>`。実施メモ参照）
- `[ApiExplorerSettings(GroupName = IntegrationOpenApi.DocumentName)]` と APIキーのスキームを付ける

**変更ファイルの想定（約14）**：エンティティ、`ProductionConfigurations.cs`、マイグレーション3つ（スクリプトで作る）、`ManufacturingOrderService.cs`、新 Controller、DTO（`Contracts/Integration/`）、`IntegrationFeed`、`ProductionTests.cs`、CodeMap、Spec.md、運用ガイドの「連携API」日英

**受入基準**：承認・展開・完了・取消・数量変更のたびに次の読み込みで出る／同じ `UpdatedAt` の行が `limit` の境目で欠けない／生産実績のフィードの応答が変わらない（`nextUpdatedSince` が増えるだけ）／`DatabaseProviderTests` が通る／SQL Server・PostgreSQL でフィードのテストが通る（日時の比較）

**実施メモ（2026-12-10）**：
- **位置を `UpdatedAt` ではなく整数列 `ChangeStamp`（UTC のティック）で比べる**ことにした。SQLite は `DateTimeOffset` の大小を SQL にできず（メモリで絞ると全件を読む）、フィードは DB 側で並べて `limit` で切る必要があるため。API の形（`updatedSince`・`afterId`）は決定事項どおり。指図を変える箇所は `order.Touch(now)` で `UpdatedAt` と `ChangeStamp` をそろえる
- 応答の `updatedAt` は `ChangeStamp` から作る。PostgreSQL の時刻はマイクロ秒までなので、`UpdatedAt` 列を返すと `nextUpdatedSince` とずれた（PG のテストで見つかった）
- **`IntegrationFeed` に `nextUpdatedSince` を足さず、別の型 `IntegrationChangeFeed<T>` にした**（カードの案から変更）。生産実績のフィードの応答に意味の無い項目を足さないため
- 既存の行の `ChangeStamp` は 0（マイグレーションの既定値。生SQLで埋めない）。最初の読み込みの先頭に出るので取りこぼさない
- 変更は17ファイル（想定約14。マイグレーションが3プロバイダー×2＋スナップショット3で9ファイルになる分を少なく見ていた。それを除くと8）

### APSI-03 作業指示のフィード（7.3 の 2）

**目的**：`GET api/integration/v1/work-orders` で、作業指示の状態・差立・実績の累計の変化を続きから読める。

- 問い合わせ：`updatedSince`・`afterId`・`orderNo`・`status`・`limit`
- 項目：作業指示番号・指図番号・工程順序・品目コード・工程コード・作業区コード・割当設備の資産番号・着手順・状態・着手／完了日時（状態履歴と生産実績から。2026-12-15 に生産実績の開始・終了を使うよう変更）・良品／不良／廃棄の累計・更新日時
- `WorkOrder` に `UpdatedAt` を足し、`WorkOrderStatusService`・`WorkOrderDispatchService`・実績の記録（`WorkOrderExecutionService`）・実績の訂正のサービスで更新する
- 累計と着手／完了日時は1回の問い合わせで集める（作業指示ごとに問い合わせない）

**変更ファイルの想定（約14）**：エンティティ、設定、マイグレーション3つ、上記サービス約4、新 Controller、DTO、`ExecutionTests.cs`、CodeMap、Spec.md、ガイド日英

**受入基準**：差立・着手・実績の記録・訂正・完了のそれぞれで次の読み込みに出る／累計が訂正後の値／実績CSV で記録しても出る（経路の共有）／PG・SQL Server で通る

**実施メモ（2026-12-10）**：作業指示には `UpdatedAt` を足さず、位置の `ChangeStamp` だけを足した（APSI-02 と同じ理由。応答の `updatedAt` はここから作り、0 の行は作成か最後の状態の変化の時刻）。`Touch` は状態の変更に加え、状態が変わらない差立し直し・完了済みへの追加記録・訂正でも呼ぶ。累計と着手／完了の日時はページの分だけ読んでメモリで集める。変更は18ファイル（想定約14。マイグレーション9を除くと9）

### APSI-04 差立の受け口（7.3 の 3）

**目的**：`POST api/integration/v1/work-orders/dispatch` で、作業指示番号・設備・着手順の配列を受け、画面の差立と同じ規則で1件ごとに採否を返す。

- 本文：`{ items: [{ workOrderNo, equipmentAssetNo, dispatchOrder }] }`。問い合わせ：`atomic`・`dryRun`。ヘッダ：`Idempotency-Key`（`IdempotencyService`）
- 1件ごとに `WorkOrderDispatchService.DispatchAsync` を通す（割当作業者は今の値のまま）。拒否の理由は `ApiText` の文言と、機械が読める `code`（未存在・状態・候補外・設備状態・スキル）
- `atomic=false` は1件ごとにセーブポイントへ戻す（採用した行だけ確定）、`atomic=true`・`dryRun=true` は全体を戻す。Webhook（`work-order.status-changed`）は確定したものだけ出る
- 書き込みの権限は画面の差立と同じ `MesRoleGroups` の定数

**変更ファイルの想定（約10）**：新 Controller（または `ProductionResultsController` と並べて置く）、DTO、`WorkOrderDispatchService.cs`（理由の種別を返す程度）、`ApiText.en.resx`、`ExecutionTests.cs`、CodeMap、Spec.md、ガイド日英

**受入基準**：画面で拒否される組み合わせが API でも同じ理由で拒否される／`dryRun` で何も変わらず通知も積まれない／`atomic` で1件拒否なら全件戻る／同じ `Idempotency-Key` の再送で二重に処理しない／PG・SQL Server でセーブポイントの戻しが通る

**実施メモ（2026-12-10）**：
- セーブポイントは使わなかった。拒否は変更の前に判定されるので、既定（atomic でない）は1件ずつ保存するだけで済む。`atomic`・`dryRun` だけ1つのトランザクションにし、戻したら追跡を消す
- 拒否の種別は `Outcome<T>` に任意の `Code` を足して運んだ（既存の呼び出しは変えない）。登録されていない作業指示・設備と同じ要求内の重複は受け口で判定する
- `Idempotency-Key` の処理を `IntegrationCsvController` から `IdempotentRequest` へ切り出した（APSI-05 でも使う）。本文はハッシュに使うので受け口で自分で読んで JSON にする
- 変更は14ファイル（想定約10。`IdempotentRequest` の切り出しと CSV 取込側の変更、Spec・ガイド日英・CodeMap・計画書で増えた）

### APSI-05 生産計画の期間置換（7.3 の 4）

**目的**：`POST api/integration/v1/production-plans/replace?from=&to=` で、範囲の生産計画を本文の CSV に丸ごと置き換える。

- 本文は `production-plans` CSV と同じ列（列の解釈は `ImportProductionPlansAsync` と共有する。別の読み取りを書かない）
- 問い合わせ：`from`・`to`（必須。製造日）・`productCode`・`processCode`・`dryRun`。ヘッダ：`Idempotency-Key`
- 範囲（と絞り込み）の既存の計画を消し、本文を取り込む。1つのトランザクション。範囲外の行があれば 422（CSV 取込の失敗と同じ結果の形）
- 応答：消した件数・足した件数・行ごとのエラー。監査ログは1件（範囲と件数）
- 権限は生産計画の CSV 取込と同じ（種別の `WriteRoles`）

**変更ファイルの想定（約10）**：`IntegrationCsvController.cs` または新 Controller、`MasterCsvService.Import.cs`（置換で呼べる入口）、DTO、`ApiText.en.resx`、`ProductionTests.cs`、CodeMap、Spec.md、ガイド日英

**受入基準**：範囲外の計画に触れない／本文に無いキーが範囲から消える／`dryRun` で件数だけ返り何も変わらない／取込の失敗で削除も戻る／予実（`plan-actual`）が置換後の計画で出る

**実施メモ（2026-12-10）**：新しい Controller `IntegrationProductionPlansController` に置いた（`IntegrationCsvController` は種別を引数に取る口だけにしておく）。置換は `CsvBundle.ImportAsync` のトランザクションの中で行い、範囲外の判定 → 削除と保存 → `ImportOneAsync` の順（取込の重なりの判定が消した後の計画を見るように、削除を先に保存する）。日付の形式の誤りは取込側の検証に任せ、範囲外の判定では二重にエラーを出さない。変更は11ファイル（想定約10）

### APSI-06 Webhook の追加（7.3 の 5）

**目的**：製造指図の承認・展開と、設備マスタの状態の変化を Webhook で知らせる。

- `ManufacturingOrderService` の承認・展開で `manufacturing-order.status-changed` を積む（形は変えない）
- `EquipmentStatusService.ChangeAsync(equipment, to, source)` を作り、`EquipmentsController`（登録・変更）・マスタCSVの設備取込・`MaintenanceOrderService`（完了で稼働可能に戻す）の代入をここへ寄せる。`equipment.status-changed` を積む（`EquipmentStatusChangedData`：資産番号・変更前・変更後・契機 `Manual`／`MasterCsv`／`Maintenance`）。登録時は通知しない（変化ではない）
- 購読できる種類・OpenAPI の `webhooks` 節・`WebhookContract.v1.json`（`MESAPP_UPDATE_WEBHOOK_CONTRACT=1`）・Webhook 画面の種類の表示名
- WebhookTasks.md の「対象外」の「製造指図の途中の状態の変化」を、このカードで実施済みに直す

**変更ファイルの想定（約16）**：`WebhookPayloads.cs`、購読の種類の定義、`ManufacturingOrderService.cs`、新 `EquipmentStatusService.cs`、DI 登録、`EquipmentsController.cs`、`MasterCsvService.Import.cs`、`MaintenanceOrderService.cs`、`WebhookContract.v1.json`、`UiText.en.resx`・`ApiText.en.resx`、`AuthTests.cs`・`MaintenanceTests.cs`、Spec.md、ガイド日英、WebhookTasks.md

**受入基準**：画面・CSV・保全完了のどの経路でも状態が変わったら1件積まれ、変わらない更新では積まれない／承認・展開で1件ずつ積まれる／約束のテストが通る（既存の種類の形が変わらない）／PG・SQL Server で通る

**実施メモ（2026-12-10）**：
- 指図は承認・展開に加えて**承認の取り消し（承認済みの指図を変更して未承認へ戻る）**でも送ることにした（カードの案は承認・展開だけ）。承認済みとして計画している受け側が、取り消しを知る手段が無くなるため。未承認のままの変更は状態が変わらないので送らない
- 設備マスタの CSV 取込では、登録済みの設備だけ `EquipmentStatusService` を通し、新しく登録する設備は直接代入する（変化ではない）。取込の失敗・検証のみでは、送信待ちの行も取込と一緒に戻る
- 約束の基準ファイルは `equipment.status-changed` と列挙 `EquipmentStatusChangeSource` の追加だけ（既存の種類の形は変わらない）
- 変更は24ファイル（想定約16。テストの3クラス・`CoreText.en.resx`・`EnumLabels`・`Enums.cs`・WebhookTasks.md・DI 登録の分が多かった）

## 順序と依存

APSI-01 は単独（APS v1.0 が使う。最初に出す）。
APSI-02 → APSI-03（フィードの共通部品を 02 で作る）。
APSI-04・05・06 は互いに独立で、02・03 にも依存しない。ただし APSI-03 と APSI-04 はどちらも `WorkOrderDispatchService` を触るので、同時に進めない。
マイグレーションは APSI-02・03 の2回（同時に作らない。スナップショットが衝突する）。

各カードで MES.md の業務プロセス：01・02 は A-20（製造指図）、03・04 は B-10-20（差立）と B-40-10（実績）、05 は A-30-10-01（生産計画）、06 は A-20 と E 系（設備保全）。

## APS 側へ返すこと

MES の実装で口・項目の名前が APS spec 7.3 の書き方から変わったら、APS の `spec.md` 7.1〜7.3 を合わせる（APS spec 7.3 の約束）。次のものは **APS の spec.md 改訂8（2026-12-10）で反映済み**：

- 7.3 の 1・2 の位置：`afterId` **または** `updatedSince` ではなく、**両方を組で**使う（`nextUpdatedSince`・`nextAfterId`）
- 7.3 の 1：完了日時に加えて取消日時も返す。既存の指図の展開・完了・取消日時は null になり得る
- 7.3 の 6：`Approve`・`Expand` 列は空で出す（APS の状態は `Status` から決める）
- 7.3 の 3：拒否の理由は `code`（`WorkOrderNotFound`・`Duplicate`・`InvalidStatus`・`UserNotFound`・`Skill`・`EquipmentNotFound`・`EquipmentUnavailable`・`NotCandidate`）と `message` で返す。担当者は差立で変えない
- 7.3 の 4：本文に範囲・絞り込みの外の行があると何も変えずに 422。応答は `deleted` と `import`（CSV 取込の結果）
- 7.3 の 5：`manufacturing-order.status-changed` は承認・展開に加えて**承認の取り消し**（`Approved` → `Draft`）でも届く。`equipment.status-changed` の項目は `equipmentAssetNo`・`fromStatus`・`toStatus`・`source`（`Manual`・`MasterCsv`・`Maintenance`）

次のものは **2026-12-15 に MES 側で変えた**（APS は 2026-12-15 の版で生産実績の区間を先に使うようにしてあるので、APS 側の直しは要らない。Spec.md 改訂171）：

- 7.3 の 2：作業指示のフィードの着手日時は「状態履歴の最初の着手」と「生産実績の最初の開始」の早いほう、完了日時は完了したことのある作業指示なら「生産実績の最後の終了」（終了の入った実績が無ければ状態履歴の最後の完了）。以前は状態履歴（操作した時刻）だけから出していたので、未着手の作業指示に実績CSVで後から実績を入れると、着手が null・完了が取り込んだ時刻になっていた。状態履歴は操作の履歴のまま変えない

## 対象外（このバックログでは作らない）

- APS 側の実装・APS からの読み込みの確かめ（APS v1.2 の作業）
- 作業指示の差立の取り消し（設備・着手順を空に戻す）を API で受けること（APS spec 7.2 にも無い）
- 全体の通し番号（変更の連番）によるフィード（「決定事項」のとおり巻き戻しで足りる）
- 製造指図の更新（数量・納期）を API で受けること（APS は MES 側で直して取込み直す運用）

### APSI-07 利用者の確認（7.3 の 7）

**目的**：APS が MES の利用者でログインさせられるよう、`POST api/integration/v1/users/verify` で利用者名とパスワードを確かめて結果を返す（APS spec.md 7.3 の 7・7.5。2026-12-16 に APS 側で足した口）。

- 判定は画面のログインと同じ（無効な利用者・ロックアウト中は通さない。間違いはロックアウトの失敗回数に数える）。トークン・リフレッシュトークン・Cookie は出さない
- 応答は常に 200 の `result`（`Verified`・`Invalid`・`LockedOut`・`MustChangePassword`）と、通ったときの利用者名・表示名・ロール。いない・無効・パスワード違いは `Invalid` にまとめる
- APIキーでだけ呼べ、キーの利用者に `ProductionManage` が要る。成功・失敗とも監査ログに残す

**変更ファイルの想定（約9）**：新 Controller、DTO、`ApiText.en.resx`、`AuthTests.cs`、CodeMap、Spec.md、ガイド日英、この計画書

**受入基準**：正しいパスワードでロールと表示名が返り、Cookie もトークンも出ない／いない・無効・パスワード違いが同じ `Invalid` になる／5回の間違いで画面のログインもロックアウトされ、確認も（パスワードが合えば）`LockedOut`、違えば `Invalid` になる／初期パスワードのままはパスワードが合ったときだけ `MustChangePassword`／作業者のキーは403、ログインのトークンとキーなしは401

**実施メモ（2026-12-17）**：
- ほかの連携API は画面確認のため JWT も通す（`IntegrationSchemes`）が、この口は `ApiKeyAuthentication.Scheme` だけにした。画面の利用者がパスワードを試す口にならないように
- 利用者がいない・無効なときも、使い捨てのハッシュと照合してから返す（応答時間で利用者の有無を分けない）。画面のログインはこの手当てをしていないので、ロックアウトの有無からは利用者がいると分かり得る（画面のログインと同じ。ロックアウトを知らせないと呼ぶ側が案内できない）
- 変更は9ファイル（想定どおり）
