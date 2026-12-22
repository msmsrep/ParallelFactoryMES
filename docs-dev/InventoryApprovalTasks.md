# 在庫調整・棚卸差異のしきい値つき承認 バックログ

在庫の数量調整（D-10-30-04）と棚卸の差異調整（D-50-10-04）は、今は登録した時点で在庫へ反映され、承認の段が無い。
**差が大きいものだけ**を承認待ちにして、承認者が認めたときに在庫へ反映する。差の小さい日常の訂正は今までどおりすぐに反映する。

1カード＝1セッションで進める（`Orchestration.md` §4.1）。カードの間はセッションをクリアし、次へ進む前に前のカードをコミットする。
新しいセッションでは「`docs-dev/InventoryApprovalTasks.md` の INVAPV-0x を実行して」とだけ頼めば着手できるように書いてある。
**着手時にカードの「変更ファイルの想定」を確かめ、完了時に実際の件数と突き合わせる**（DoD 5）。
これまでのバックログでは、想定がいつも少なすぎた（訳の resx・CodeMap・CSV の列の約束・ガイドの英語版を数え忘れる）。今回の想定はそれを含めて書いてある。

## 背景（2026-12-21 に確かめた今の作り）

- 数量調整は `LotOperationService.AdjustAsync`（`Api/Services/LotOperationService.cs`）。画面の `POST api/inventory/adjust` と、実績CSV `inventory-operations` の `Operation=Adjust` の両方から呼ばれる。理由は必須で、監査ログに `before/after/reason` を残す。差分を `InventoryService.AddAsync`／`RemoveAsync`（区分 `Adjust`）で反映する。
- 棚卸の確定は `StocktakeService.FinalizeAsync`。実棚入力済みの明細について、**確定した時点の現在庫**と実棚の差を区分 `StocktakeAdjust` で反映し、状態を `Finalized` にする。実績CSV `stocktake-counts` の `Finalize=true` も同じメソッドを呼ぶ。
- 状態は `StocktakeStatus`（`Instructed`／`Finalized`／`Canceled`）だけで、承認の段は無い。
- 権限はどちらも `MesRoleGroups.InventoryManage`（システム管理者・生産管理担当者・物流担当者）。
- **品目マスタに単価が無い**（`Product` に価格・原価の項目は無い）。金額でしきい値を決めることはできない。
- CSV取込の結果 `CsvImportResult` には `Warnings`（エラーではなくロールバックしない伝言）がある。
- Webhook のイベントに在庫の数量の変化は無い（`lot.status-changed` は状態の変化だけ）。

## 決定事項（2026-12-21。推奨案）

| 論点 | 決定 | 理由 |
|:--|:--|:--|
| 1. しきい値の単位と持ち方 | **品目ごとの数量**。品目マスタに `AdjustApprovalThreshold`（decimal?、正の数）を足す。**空なら承認しない**（今までどおり）。差の絶対値 \|調整後 − 調整前\| がしきい値を**超えたら**承認待ち（同じ値は通す） | 単価が無いので金額は使えない。割合は今の在庫が0のとき（新しく在庫を作る調整）に決まらない。単位（個・kg）は品目ごとに違うので、全体で1つの数量にはできない。空を既定にすれば、使わない工場の動きは変わらない |
| 1-2. しきい値以下の調整の繰り返し（2026-12-21 のレビューで追加） | 1回の差ではなく、**同じ製造日に同じロット×ロケーションへした数量調整・棚卸調整の差の合計**（今回を含む。符号つき）の絶対値で判定する。棚卸の確定も明細ごとに同じ合計（明細の差を含む）で判定する（2026-12-21 の2回目のレビューで変更。`AdjustmentDayTotalService`）。その日に承認があったら、直近の承認より後の調整だけを数える（承認した調整そのものも除く）。申請に合計 `DayTotalDelta` を残し、画面に出す。承認には棚卸の承認（承認待ちを経た確定）も含む。初めは棚卸調整を合計に入れず棚卸は明細の差だけで判定していたが、それでは棚卸を作り直してしきい値以下の差を繰り返し確定すれば承認を避けられるので、両方を同じ合計に入れた（Spec.md 改訂186）。区分が同じ「調整」の受入取消・製造実績の訂正は数えない。在庫トランザクションの印 `IsQuantityAdjustment` で見分ける（2026-12-22 の3回目のレビューで追加。Spec.md 改訂191） | 1回ごとの判定だと、しきい値10の品目で −9 を繰り返せば承認なしでいくらでも減らせる。製造日で区切るのは、日次の点検の単位と揃え、前日までの訂正で今日の調整が止まらないようにするため。承認者は申請に出た合計を見て認めるので、承認の後まで数え続けると小さな訂正まで承認待ちになる。符号つきにするのは、数え違いの行き来（−5 → +5）で承認待ちにしないため |
| 2. 承認待ちの持ち方 | **新しいエンティティ `InventoryAdjustmentRequest`**（調整の申請）。ロット・ロケーション・申請時の数量（before）・調整後の数量（after）・理由・状態（承認待ち／承認／却下）・申請者・申請日時・承認者・処理日時・却下理由。**承認するまで在庫も在庫トランザクションも動かさない** | 在庫トランザクションに状態を持たせると、在庫の集計・トレース・連携APIのすべてで「承認待ちを除く」判定が要り、漏れたところで数が合わなくなる。申請を別に持てば、在庫の側は何も変えずに済む |
| 2-1. 承認するときの在庫 | 承認の時点で**今の在庫が申請時の数量（before）と同じときだけ**、after に合わせて反映する。違えば競合で拒否し、却下して申請し直してもらう | 申請のあとに払出や移動があると、after に合わせると申請者の意図と違う数になる。差分を足す方式も、何に対する差分か分からなくなる |
| 2-2. 棚卸の承認待ち | 棚卸は申請を別に作らず、`StocktakeStatus` に **`PendingApproval`（承認待ち）を末尾に**足す。どれか1つの明細の差がしきい値を超えたら、確定の操作で承認待ちになる。承認すると今の `FinalizeAsync` の反映処理を行って `Finalized` にし、却下すると `Instructed` に戻す（実棚を直して確定し直せる）。確定の操作をした本人は取り下げて `Instructed` に戻せる（2026-12-21 の2回目のレビューで追加。Spec.md 改訂187） | 棚卸は明細のまとまりで確定するので、明細ごとに申請を作るより、棚卸の単位で承認する方が棚卸表と合う。差は**承認の時点の現在庫**で取る（今の確定と同じ「実棚に合わせる」）。承認者が認めるのは実棚の数なので、申請と承認の間に在庫が動いても実棚に合わせるのが正しい |
| 2-3. 承認と取下げ・却下の重なり（2026-12-22 の3回目のレビューで追加） | 棚卸と調整の申請に、在庫と同じ `ConcurrencyStamp` を持たせ、変えるたびに書き換える（棚卸は実棚を変えたときも）。棚卸の承認・却下は**見ていた版を必ず送り**、今と違えば 409 で断る。調整の申請は版を送らない（Spec.md 改訂190） | 版が無いと、取下げが読み込んだ後に承認が保存されたとき、在庫は動いたのに状態が指示・取下げに戻る。また棚卸は取り下げて実棚を直し、同じ棚卸のまま確定し直せるので、承認者が古い画面で押すと見ていない実棚を承認してしまう。調整の申請は直せず、申請し直すと別の申請になるので、見た内容と違うものを承認することはない |
| 3. 承認待ちの間のロット | **引当・払出から外さない**（`LotUsabilityPolicy` は変えない） | 数量の訂正を待つ間に生産を止めると、承認待ちのせいで現場が止まる。外さない代わりに、2-1 の「数量が変わったら承認しない」で守る |
| 3-1. 同じ在庫への二重の申請 | 同じロット×ロケーションに承認待ちがあるときは、新しい調整を拒否する（サービスで判定する）。同時の申請に備え、承認待ちの間だけロットIDを持つ `PendingLotId` と（`PendingLotId`, `LocationId`）の一意索引で、承認待ちを DB でも1件に限る（2026-12-21 の2回目のレビューで追加。Spec.md 改訂188） | 一意索引に条件（承認待ちの行だけ）を付けると、3プロバイダーで書き方が違う SQL になる（マイグレーションに生SQLを書かない規約）。NULL を重複に数えない一意索引なら、状態の条件を書かずに済む（SQL Server は EF Core が IS NOT NULL の条件を付ける） |
| 4. CSV で超えた行 | **エラーにせず承認待ちとして登録**し、取込結果の `Warnings` に「承認待ちにした」と行番号つきで返す。列は増やさない | フォルダ連携・連携APIで WMS などから流す調整を、しきい値を設けた途端にファイルごと失敗させると、連携先の流れが止まる。承認の要否は MES 側の決まりなので、送り手に知らせるだけにする。CSVの列の約束も変わらない |
| 4-1. 品目マスタCSV | `products` に**任意の列** `AdjustApprovalThreshold` を足す（省けば空＝承認しない） | 列の約束（Spec.md 3.8）：新しい列は省けば今までどおりに動く任意の列で足す |
| 5. 承認できるロール | 新しい組み合わせ `MesRoleGroups.InventoryApprove`＝**システム管理者・生産管理担当者**（物流担当者を除く） | 申請するのは主に物流担当者なので、同じロールが承認できると承認の意味が薄れる |
| 5-1. 自分の申請の承認 | **禁止**（システム管理者でも、申請者と同じ利用者は承認・却下できない）。申請の取下げは申請者もできる（却下と同じ扱いで理由を残す） | 自分で承認できると、しきい値を超えた調整を1人で通せる。1人で回す工場（デスクトップ版など）は、しきい値を空のままにすれば今までどおり使える |
| 5-2. 実棚を入れた人の承認（2026-12-21 の2回目のレビューで確認） | **許可する**。棚卸で本人の承認を禁じるのは確定の操作をした利用者（`ApprovalRequestedByUserId`）だけで、実棚数を登録した利用者は見ない | 利用者の判断（2026-12-21）。確定の操作をした人は承認できないので、実棚を入れた人が承認しても、確定と承認は別の2人の操作になる |
| 6. 却下 | 却下には理由が必須。在庫は変わらない。監査ログに `before/after/reason` を残す | 変更前後を追跡する操作の規約（CLAUDE.md） |
| 6-1. Webhook | **このバックログでは足さない**（「対象外」に置く） | 承認待ちを班長のチャットへ知らせたい要望は出ていない。足すとイベントの約束（`WebhookContract.v1.json`）が増え、消せなくなる |

## 進み具合

| カード | 状態 |
|:--|:--|
| INVAPV-01 設計（この計画書） | 完了（2026-12-21） |
| INVAPV-02 品目マスタのしきい値 | 完了（2026-12-21。Spec.md 改訂180） |
| INVAPV-03 在庫調整の承認待ち（API） | 完了（2026-12-21。Spec.md 改訂181） |
| INVAPV-04 棚卸確定の承認待ち（API） | 完了（2026-12-21。Spec.md 改訂182） |
| INVAPV-05 承認待ちの画面とガイド | 完了（2026-12-21。Spec.md 改訂183） |

---

## INVAPV-02 品目マスタに調整の承認のしきい値を足す

- 目的: 品目ごとに「この数量を超える調整は承認が要る」を決められるようにする。この段階では値を持つだけで、判定には使わない。
- 変更対象:
  - `src/MesApp.Core/Entities/Masters.cs`（`Product.AdjustApprovalThreshold`）
  - `src/MesApp.Infrastructure/Configurations/MasterConfigurations.cs`（品目の設定。精度は既存の数量の列に合わせる）
  - マイグレーション（`./scripts/Migrations.ps1 -Add AddProductAdjustApprovalThreshold`。3プロバイダー）
  - `src/MesApp.Core/Contracts/Masters/MasterContracts.cs`（品目の要求・応答。任意の引数として末尾に足す）
  - `src/MesApp.Api/Controllers/ProductsController.cs`（正の数の検証）
  - `src/MesApp.Api/Services/MasterCsvKinds.cs`・`MasterCsvService.Import.cs`・`MasterCsvService.cs`（出力。任意の列 `AdjustApprovalThreshold`）
  - `tests/MesApp.Api.Tests/CsvContract.v1.json`（`$env:MESAPP_UPDATE_CSV_CONTRACT='1'` で更新）
  - `src/MesApp.Client.Web/Pages/Masters/ProductsTab.razor`・`Shared/UiText.en.resx`
  - `src/MesApp.Api/Localization/ApiText.en.resx`（検証の文言）
  - `tests/MesApp.Api.Tests/MasterTests.cs`・`MasterCsvTests.cs`
  - `Spec.md`（5.1 Product・3.8 CSV の列・改訂履歴）、`docs-dev/CodeMap.md`（品目マスタの行）
- 変更禁止: 既存の品目の列・DTO の位置引数の順序、在庫・棚卸のサービス、`Migrations/**` を手で書くこと
- 受入条件(DoD):
  - 0以下・数でない値は単票APIとCSVの両方で入力不正
  - CSV で列を省くと今までどおりに取り込め、値は空のまま（既存の CSV テストが全部通る）
  - 出力した CSV をそのまま取り込み直すと値が戻る
  - `DatabaseProviderTests` が通る。実DB（SQL Server・PostgreSQL）で `MasterTests`・`MasterCsvTests` が通る
- 参照: 決定事項 1・4-1 / Spec.md §5.1・§3.8 / MES.md A-40-10
- 想定層: L1 / effort: xhigh（データモデル・CSV取込）
- 変更ファイルの想定: 14〜16（マイグレーション3組を除く）

## INVAPV-03 在庫調整の承認待ち（モデル＋API）

- 目的: しきい値を超える数量調整を承認待ちにし、承認したときに反映する。
- 変更対象:
  - `src/MesApp.Core/Entities/Inventory.cs`（`InventoryAdjustmentRequest`）・`Entities/Enums.cs`（`InventoryAdjustmentRequestStatus`：承認待ち・承認・却下・取下げ）
  - `src/MesApp.Core/Localization/EnumLabels.cs`・`CoreText.en.resx`
  - `src/MesApp.Infrastructure/MesAppDbContext.cs`（`DbSet`）・`Configurations/InventoryConfigurations.cs`
  - マイグレーション（`./scripts/Migrations.ps1 -Add AddInventoryAdjustmentRequests`）
  - `src/MesApp.Core/Constants/MesRoleGroups.cs`（`InventoryApprove`）
  - `src/MesApp.Api/Services/LotOperationService.cs`（`AdjustAsync` でしきい値を判定して申請を作る。承認・却下・取下げを足す。承認の反映は今の調整の処理を共通にして使う）
  - `src/MesApp.Api/Controllers/InventoryController.cs`（`GET api/inventory/adjustment-requests?status=`・`POST .../{id}/approve`・`.../{id}/reject`・`.../{id}/withdraw`。承認待ちにした調整は **202** と申請を返す）
  - `src/MesApp.Core/Contracts/Inventory/`（申請の DTO）
  - `src/MesApp.Api/Services/ActualCsvService.Inventory.cs`（承認待ちにした行を `Warnings` に足す）
  - `src/MesApp.Api/Localization/ApiText.en.resx`
  - `tests/MesApp.Api.Tests/InventoryTests.cs`
  - `Spec.md`（3.4・5.3・6.1 の権限・改訂履歴）、`docs-dev/CodeMap.md`（在庫オペレーションの行）
- 変更禁止: しきい値が空・以下の調整の動きと応答（200 とロット）、`InventoryService` の増減処理、`LotUsabilityPolicy`、実績CSVの列
- 受入条件(DoD):
  - しきい値が空、または差がしきい値以下：今までどおりすぐに反映（既存テストが全部通る）
  - 差がしきい値を超える：202 で申請が返り、在庫・在庫トランザクションは増えない
  - 承認：今の在庫が申請時と同じなら after に反映し、在庫トランザクション（区分 `Adjust`）の備考に申請の理由が入る。違えば 409 で反映しない
  - 却下・取下げ：在庫は変わらない。却下は理由が必須
  - 申請者と同じ利用者の承認・却下は 403 か 409（どちらにするか実装時に決めてテストに書く）。物流担当者は承認できない（403）
  - 同じロット×ロケーションに承認待ちがあると新しい調整は 409
  - 実績CSVで超えた行は取込が成功し、`Warnings` に行番号つきで載り、申請が作られる
  - 監査ログ：申請・承認・却下に `before/after/reason`
  - `DatabaseProviderTests` が通る。実DBで `InventoryTests` が通る
- 参照: 決定事項 2・2-1・3・3-1・4・5・5-1・6 / Spec.md §3.4・§5.3 / MES.md D-10-30-04
- 想定層: L1 / effort: xhigh（在庫更新・データモデル・CSV取込）
- 変更ファイルの想定: 17〜19（マイグレーション3組を除く）。多いが、申請の作成と承認は1つの流れで、分けると片方だけでは動かない

## INVAPV-04 棚卸確定の承認待ち（API）

- 目的: しきい値を超える差がある棚卸は、確定の操作で承認待ちにし、承認したときに差異を反映する。
- 変更対象:
  - `src/MesApp.Core/Entities/Enums.cs`（`StocktakeStatus.PendingApproval` を**末尾に**）・`EnumLabels.cs`・`CoreText.en.resx`
  - `src/MesApp.Core/Entities/Inventory.cs`（`Stocktake` に申請者・申請日時・却下理由。確定者・確定日時は今の列を承認者に使う）
  - `src/MesApp.Infrastructure/Configurations/InventoryConfigurations.cs`
  - マイグレーション（`./scripts/Migrations.ps1 -Add AddStocktakeApproval`）
  - `src/MesApp.Api/Services/StocktakeService.cs`（確定でしきい値を判定。承認・却下を足す。承認待ちの間は実棚の登録と取消を拒否する）
  - `src/MesApp.Api/Controllers/StocktakesController.cs`（`POST {id}/approve`・`{id}/reject`。権限は `InventoryApprove`）
  - `src/MesApp.Core/Contracts/Inventory/` の棚卸の DTO（申請者・却下理由を末尾に）
  - `src/MesApp.Api/Services/ActualCsvService.Inventory.cs`（`Finalize=true` で承認待ちになった棚卸を `Warnings` に）
  - `src/MesApp.Api/Localization/ApiText.en.resx`
  - `tests/MesApp.Api.Tests/InventoryTests.cs`
  - `Spec.md`（3.4 棚卸・5.3 Stocktake・改訂履歴）、`docs-dev/CodeMap.md`（棚卸の行）
- 変更禁止: しきい値以下の確定の動き、実棚数の登録 API の契約、CSV の列、倉庫業務進捗の数え方（承認待ちは未完了として数えるかを実装時に確かめ、変えるなら Spec.md に書く）
- 受入条件(DoD):
  - どの明細もしきい値以下：今までどおり確定する（既存テストが全部通る）
  - 1つでも超える：確定の操作で `PendingApproval` になり、在庫は変わらない
  - 承認：承認の時点の現在庫と実棚の差で反映して `Finalized`。却下：`Instructed` に戻り、実棚を直して確定し直せる
  - 承認待ちの間は実棚の登録・取消が 409
  - 申請者と同じ利用者は承認できない。物流担当者は承認できない（403）
  - 実績CSV `stocktake-counts` の `Finalize=true` で超えると取込は成功し、`Warnings` に載る
  - 実DBで `InventoryTests` が通る
- 参照: 決定事項 1・2-2・4・5・5-1・6 / Spec.md §3.4・§5.3 / MES.md D-50-10-04〜05
- 想定層: L1 / effort: xhigh（在庫更新・データモデル）
- 変更ファイルの想定: 13〜15（マイグレーション3組を除く）

## INVAPV-05 承認待ちの画面とユーザーガイド

- 目的: 承認者が承認待ちを見て、承認か却下を選べるようにする。申請者は自分の申請を取り下げられるようにする。
- 変更対象:
  - `src/MesApp.Client.Web/Pages/Inventory.razor`（調整が承認待ちになったときの表示と、承認待ちの一覧・承認・却下・取下げ）
  - `src/MesApp.Client.Web/Pages/Stocktakes.razor`（承認待ちの棚卸の承認・却下）
  - `src/MesApp.Client.Web/Shared/UiText.en.resx`
  - `docs/logistics.md`・`docs/en/logistics.md`（在庫調整・棚卸の節）、`docs/roles.md`・`docs/en/roles.md`（権限の表）、`docs/reference.md`・`docs/en/reference.md`（棚卸の状態。「承認は単段階」の行も見直す）
- 変更禁止: API（03・04 で確定済み）、新しい CSS クラス
- 受入条件(DoD):
  - 承認の操作は `<AuthorizeView Roles="@MesRoleGroups.InventoryApprove">` で隠す（API と同じ定数）
  - `./scripts/I18nCheck.ps1` が終了コード 0。`./scripts/GuideEnCheck.ps1 -Strict` で今回のファイルの指摘が0件
  - preview で、調整の申請→承認、棚卸の承認待ち→却下→確定し直し、を一度ずつ確かめる
- 参照: Spec.md §6.1・§7.9
- 想定層: L2 / effort: medium
- 変更ファイルの想定: 9〜10

---

## 対象外（このバックログではやらない）

- **廃棄・返品・払出戻し・分割・統合への承認**：数量を変える操作だが、数え間違いの訂正ではなく、理由のはっきりした業務の操作なので対象にしない。要望が出たら同じしきい値を使って足せる。
- **金額でのしきい値**：品目マスタに単価が無い。単価を持つなら原価計算の範囲になるので別に計画する。
- **多段の承認・代理承認・期限での上位者への回付**：単段で足りるかを運用で確かめてからにする。
- **承認待ちの Webhook**（例 `inventory-adjustment.requested`）：通知の要望が出てから足す。足すときは `WebhookContract.v1.json` を更新する。
- **品目区分ごとの既定のしきい値**：品目が多い工場で要るなら、品目区分に既定値を持たせ、品目の値を優先する形で足せる。
