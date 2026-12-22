---
description: マスタ（エンティティ＋API＋画面タブ＋CSV＋テスト）の追加を定型手順で実行する
argument-hint: "<マスタ名（例: 取引先マスタ）>"
allowed-tools: Read, Grep, Glob, Edit, Write, PowerShell, Bash
---

追加するマスタ: $ARGUMENTS

既存マスタの**完全な模倣**で実装する。設計を新しく起こさない。参照する手本は
`LocationsController.cs`（推奨ロケーションの `recommendations` は除く）＋ `Web/Pages/Masters/LocationsTab.razor`（最小構成のマスタ）。
この手順と手本・`CLAUDE.md` の規約が食い違うときは、手本と規約に従い、食い違いを報告する。

## 事前確認（実装前に必ず出す）

1. 項目一覧（列名・型・必須・既定値）と一意キーをユーザーに確認する。**確認が取れるまでコードを書かない。**
2. `docs-dev/CodeMap.md` で近いマスタを特定し、手本にするファイルを1つ決めて宣言する。
3. `Spec.md` の 5.1 を grep し、エンティティを追記すべき箇所を特定する。

## 実装順序（各ステップ完了後に次へ）

1. **エンティティ**: `Core/Entities/Masters.cs` にクラス追加（`IDeactivatableMaster` を実装）。`Id` / 一意コード / `IsActive` を持たせる。
   区分・ステータス系は `Core/Entities/Enums.cs` に追加し、表示名を `Core/Localization/EnumLabels.cs` と `CoreText.en.resx` に足す。
2. **DbContext**: `Infra/MesAppDbContext.cs` に `DbSet` を、`Infra/Configurations/MasterConfigurations.cs` に `IEntityTypeConfiguration<T>` のクラス（一意インデックス・必須・最大長）を追加（`ApplyConfigurationsFromAssembly` で自動で読み込まれる）。既存マスタの記述に揃える。
3. **マイグレーション**: `./scripts/Migrations.ps1 -Add Add<Name>Master` で3プロバイダー（SQLite / PostgreSQL / SQL Server）にまとめて追加する（`DatabaseProviderTests` まで流れる）。
   生成物は**開かない・編集しない**。
4. **DTO**: `Core/Contracts/Masters/MasterContracts.cs` に `<Name>Request` / `<Name>Response` を `record` で追加。
5. **Controller**: `Api/Controllers/<Name>sController.cs`。
   - `[ApiController]` / `[Route("api/<kebab-case複数形>")]` / `[Authorize]`（クラスに `Roles` は付けない）
   - プライマリコンストラクタで `(MesAppDbContext db, IAuditLogger auditLogger)`
   - クラスのXMLコメントに「（Spec.md 5.1 <Entity>。<MES No>）」を書く
   - List（`includeInactive`）/ Get / Create / Update / Deactivate。書き込みは `[Authorize(Roles = MesRoleGroups.MasterWrite)]`
   - 参照は `AsNoTracking()`、全アクションに `CancellationToken ct`
   - エラーは `ProblemResultExtensions` と `ApiText.T` で返す：`this.ConflictProblem(ApiText.T("…コード '{0}' は既に存在します。", request.Code))`
   - 作成・更新の後に `auditLogger.LogAsync("Master", "Create"|"Update", nameof(<Entity>), …)`
   - 削除は物理削除ではなく無効化。`this.DeactivateMasterAsync<<Entity>>(db, auditLogger, id, x => $"code={x.Code}", ct)` を使う（監査ログも残る）
6. **画面タブ**: `Web/Pages/Masters/<Name>sTab.razor` を `LocationsTab.razor` の構造で作る。
   - `@inject HttpClient Http` / 冒頭の根拠コメント / `<Notice>` / `<AuthorizeView Roles="@MesRoleGroups.MasterWrite">`（編集・無効化のボタンも囲む）
   - 文言は `L["原文"]`、区分値は `EnumLabels.Of(x)`、API の失敗は `ReadErrorAsync` で読む
   - `<CsvIoPanel Kind="…" Label="@L["…"]" KeyLabel="@L["…"]" OnImported="LoadAsync" />` / 既存CSSクラスのみ使用
7. **タブ登録**: `Web/Pages/MastersPage.razor` にボタン（`TabClass`）と `@switch` の分岐を追加し、冒頭の説明文にもマスタ名を足す。
8. **CSV**: 列は外部連携との約束になる（Spec.md 3.8）。
   - `Api/Services/MasterCsvKinds.cs`: 定数と `CsvKindInfo`（列名は英語固定、Labelは日本語、必須列・説明を明記）を追加し、`ImportOrder` の**末尾**に足す（既存の番号を変えない）
   - `Api/Services/MasterCsvService.cs` に出力、`MasterCsvService.Import.cs` に取込を、既存マスタと同じ形で追加
   - `$env:MESAPP_UPDATE_CSV_CONTRACT='1'` で `MasterCsvTests` の「CSVの列の約束」を流し、`Tests/CsvContract.v1.json` を更新する（終わったら環境変数を消す）
9. **英訳**: API の文言とCSVの Label・説明は `Api/Localization/ApiText.en.resx`、画面の文言は `Web/Shared/UiText.en.resx` に、原文をキーにして足す。`./scripts/I18nCheck.ps1` で取りこぼしがないことを確かめる。
10. **テスト**: `Tests/MasterTests.cs` にCRUD＋権限、`Tests/MasterCsvTests.cs` に入出力を追加。`ApiFactory` / `TestAuth` を使う。
11. **仕様更新**: `Spec.md` の 5.1（データモデル）と 6章（画面一覧）に追記し、冒頭に改訂履歴行を追加。
12. **ユーザーガイド**: `docs/masters.md` と英語版 `docs/en/masters.md` に追記し、`./scripts/GuideEnCheck.ps1 -Strict` を通す。CSVの種別を載せている `docs/integration.md`（英語版も）と `samples/master-csv/README.md` も確認する。
13. **CodeMap 更新**: `docs-dev/CodeMap.md` の該当 Division に行を追加。

## 完了判定

`/verify` を実行し、DoD 5項目すべてが○になってから完了と報告する。
同じエラーで2回失敗したら、3回目を同じやり方で試さず前提を疑う（Orchestration.md §5.2）。
