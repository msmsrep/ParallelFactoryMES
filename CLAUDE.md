# CLAUDE.md — Parallel Factory MES

.NET 10 / ASP.NET Core API + Blazor WebAssembly の製造実行システム（MES）。
**応答・コード内コメント・UI文言・コミットメッセージはすべて日本語。**

作業の進め方（effort の選び方・タスクカードが要る条件・セッションの区切り・レビューの条件）は `Orchestration.md`。
ここには、コードを読んでも分からない約束とその理由だけを書く。書き方は同じ種類の既存ファイルに揃える。

## コマンド

ビルド（生ログを流さない。必ずフィルタを通す）:
```powershell
dotnet build ParallelFactoryMES.slnx -v q --nologo 2>&1 | Select-String -Pattern "error|warning CS|Build succeeded|ビルドに成功" | Select-Object -First 40
```

テスト:
```powershell
dotnet test ParallelFactoryMES.slnx -v q --nologo 2>&1 | Select-String -Pattern "error|Failed|Passed!|成功!|失敗|合計" | Select-Object -First 40
```

失敗時のみ該当クラスを単体で再実行して詳細を取る:
```powershell
dotnet test tests/MesApp.Api.Tests --filter FullyQualifiedName~MasterCsvTests -v n
```

テストを流す回数（全テストは約3分かかる）：作業中は変更に関係するクラスだけを流し、全テストは最後に1回流す。通ったテストは、その後にコードを変えていなければ流し直さない。
ただし、誤りが業務データを壊す領域（データモデル・認証・在庫更新・実績/原価計算・CSV取込）とマイグレーションは、必要なだけ確かめてよい。

画面・APIの文言を足したり書き換えたりしたとき（訳の無いキーと `L[...]` を通っていない日本語を一覧にする。CI でも流れる）:
```powershell
./scripts/I18nCheck.ps1
```

アプリ起動は `.claude/launch.json` の `mesapp`（preview_start）を使う。シェルから `dotnet run` を常駐させない。

決まった手順はコマンドにしてある。当てはまる作業では、始める前に読む:

| コマンド | 使うとき |
|:--|:--|
| `/add-migration` | エンティティか `Configurations/` を変えた。3プロバイダーに同じ名前で追加する（`scripts/Migrations.ps1`。手で `dotnet ef` を打たない） |
| `/test-db` | DBに触れる変更をした。PostgreSQL / SQL Server で同じテストを流す |
| `/update-contract` | CSVの列か Webhook の本文を足した |
| `/edit-guide` | `docs/` を直す。日本語版と英語版は同じコミットで直す |
| `/add-master` | マスタを追加する |
| `/task-card`・`/verify` | タスクカードの生成・ビルド＋テスト＋DoD判定 |

## 構成（依存は Core ← Infrastructure ← Api、Client.Web → Core）

**探索はまず `docs-dev/CodeMap.md`**（業務機能 → Controller / エンティティ / 画面 / テストの対応表）を見る。足りない分だけ、パスを絞って検索する。

- `MesApp.Core` は外部依存なし。DTO は `Contracts/<領域>/`、ロールは `Constants/`。
- マイグレーションは3か所に分かれる：SQLite 用は `MesApp.Infrastructure/Migrations/`、ほかは `MesApp.Migrations.PostgreSql` / `.SqlServer`。
- DB は既定 SQLite（`mesapp.db`）、`Database:Provider` で切替（Spec.md 4章）。起動時に `MigrateAsync()` で自動適用される。

## 読み込み禁止・注意

- 3か所の `Migrations/**`（`*.Designer.cs`・スナップショット含む）— **開かない・手で直さない**（`.claude/settings.json` で拒否している）。生成物で量が多い。スキーマは `Configurations/` とエンティティで確認する。
- `Spec.md`（約1,000行）/ `MES.md`（約500行）— **全文を読まない。grep で該当節・該当業務Noだけ**を読む。
- `MES.md` は ENAA 著作物のためリポジトリに含めない（`.gitignore` 済み・ローカルのみ）。内容を他ファイルに転記しない。
- 大きいファイル（`MasterCsvService.Import.cs` は約2,000行、テストクラスは1,000行超が多い）は、検索してから必要な範囲だけを読む。

## データと外部との約束

- **マイグレーションに生SQLを書かない**。3方言で書き分けることになる。データの手当ては C# の起動時処理かサービス側で行う。
- **CSVの列は連携API・フォルダ連携の約束**（Spec.md 3.8）。列は消さない・必須の列を増やさない（省けば今までどおりに動く任意の列で足す）・改名は以前の名前を `CsvColumnInfo.Aliases` に残す。
- **Webhook の本文も受け側との約束**（Spec.md 3.8）。項目は消さない・名前と型を変えない・null になり得るようにしない・列挙の値を消さない。data は `WebhookPayloads.cs` の型だけを使う。
- Webhook の通知は、状態を変えるサービスの中で `SaveChanges` の前に `WebhookPublisher.EnqueueAsync` で積む（業務と同じトランザクションにして、片方だけ残らないようにする）。

## API 側の規約

- クラスに `[Authorize]` だけを付け、**`[Authorize(Roles = ...)]` は書き込み系のアクションに付ける**。クラスに付けると属性がアクションと合成され、参照系を開放できなくなる。
- ロールの組み合わせは `MesRoleGroups` の定数を使い、**API と画面で同じ定数にする**（別々に書くと片方だけ直したときに表示と権限がずれる）。新しい組み合わせが要るときだけ足す。
- クラスの XML コメントに**根拠を書く**：`/// <summary>ロケーションマスタ（Spec.md 5.1 Location。D-50-20-01）</summary>`。画面は冒頭に `@* 同じ形 *@`。仕様と業務プロセスまでたどれるようにするため。
- 参照系は `AsNoTracking()`、全アクションに `CancellationToken ct`。エンティティを直接返さず DTO（`record`）にする。
- エラーは `new ProblemDetails` を直接書かず `ProblemResultExtensions` を使う（画面が Title を読むので、応答の形を揃える）。重複は `ConflictProblem`、未存在は `NotFoundProblem`、入力不正は `BadRequestProblem`。
- 作成・更新・削除の後に `auditLogger.LogAsync(...)` を呼ぶ。**変更前後を追跡する操作（訂正・調整・ステータス変更）は `detail:` に `new { before, after, reason }` を渡す**（JSONで保存される）。要約で足りる操作は文字列でよい。
- **複数の経路で必要になる業務判定は Controller に書かず `Api/Policies/` に置く**（`LotUsabilityPolicy` など）。Controller は結果を `ProblemDetails` に変換するだけにする。経路ごとに書くと判定が食い違う。
- **ロット・作業指示のステータスを直接代入しない**。`LotStatusService` / `WorkOrderStatusService` 経由で変え、遷移を状態履歴に残す（Spec.md 5.2・5.3）。製造指図・検査指示も Controller で代入せず、`ManufacturingOrderService` / `InspectionService` に集める（状態履歴は持たず監査ログで追う）。

## 文言（多言語対応。Spec.md 7.9）

- 利用者に見せる文言は、API は `ApiText.T("原文", 値…)`、画面は `L["原文", 値…]` で包み、英訳を `Api/Localization/ApiText.en.resx` / `Client.Web/Shared/UiText.en.resx` に原文をキーにして足す。
- 原文がキーなので、**値は補間せず `{0}` で渡す**：`ApiText.T("ロケーションコード '{0}' は既に存在します。", request.Code)`。状態・区分は `EnumLabels.Of(x)` で表示名にする。
- **保存される文字列（在庫トランザクションの備考・状態履歴の理由・監査ログ・単位の既定値「個」など）とサーバーのログは包まない**。記録が表示言語で変わってしまう。画面側ではその行に「訳さない」と書く（`I18nCheck.ps1` が飛ばす）。
- 文を太字やタグで区切らず1文にまとめる（語順が変わると訳せない）。共通部品に渡す文言は呼び出し側で訳す。三項演算子で `null` と並べるときは `.Value` を付ける。

## クライアント側の規約

- API の失敗応答は `ReadErrorAsync` で読む（サーバーの日本語・英語のメッセージをそのまま出すため、読み取りを各画面に書かない）：`if (await response.ReadErrorAsync(L["登録に失敗しました。"]) is { } error) { _error = error; return; }`
- 結果の表示は `<Notice>`、CSV 入出力は `<CsvIoPanel>` を使う（表示と操作を全画面で揃える）。CSS も既存のクラスで組み、新しく増やさない。
- `<AuthorizeView>` は**書き込みの操作要素だけを隠し**、画面自体は開けたままにする（参照系は開放する方針）。
- **タブを持つ画面は1ファイルに詰めない**。`Pages/<領域>Page.razor`（タブバーと `@switch` だけ）＋ `Pages/<領域>/<名前>Tab.razor` に分ける（`MastersPage` / `MaintenancePage` が見本。フォルダ名とファイル名が衝突するのでページ側に `Page` を付ける）。
- 独立画面は `Layout/NavMenu.razor`、マスタ画面は `MastersPage.razor` に導線を足す。

## テストの規約

- 新しいテスト基盤は作らない。`ApiFactory`（テストごとに一時 SQLite）・`TestAuth`・`Phase3TestData` を使い、領域ごとの既存クラスに足す。
- **画面のテスト（`tests/MesApp.Client.Web.Tests`、bUnit）は全画面に効く横断的な振る舞いに限る**（`MainLayout` の初期パスワード誘導・`ErrorBoundary` 等）。個別画面はAPIテストと手動確認でカバーし、画面ごとのテストは増やさない。

## 完了の定義（DoD・全項目必須）

1. ビルド成功、**新規の警告を増やしていない**
2. `dotnet test` 全緑
3. 仕様に触れる変更なら `Spec.md` を同一コミットで更新（改訂履歴行も追加）
4. その変更が MES.md のどの業務プロセス（No）に当たるか説明できる
5. 変更が依頼（カードがあればカード）の範囲に収まっている。気づいた改善は手を付けず、最後に挙げる。依頼を終えるのに必要な範囲外の修正だけは行い、理由を報告する

機械的に確認できることは build / test / grep で確認する。推測で「直った」と言わない。

## 着手の前に

- データモデル・認証・在庫更新・実績/原価計算・CSV取込の振る舞いを変える作業、設計の選択がある作業、複数セッションに分ける作業は、**先にタスクカードで了承を得る**（Orchestration.md §4.1）。それ以外はそのまま着手してよい。
- 「〜できる？」のような質問には、実装せずに可否と方針を答える。
