# 見た目を確かめるデモサイト（GitHub Pages） バックログ

ユーザーガイドと同じ GitHub Pages（`https://msmsrep.github.io/ParallelFactoryMES/`）の下の `/demo/` で、
画面を触って見た目を確かめられるデモを常時公開する。**データは更新できない（見るだけ）**。サーバーは置かない。

1カード＝1セッションで進める（`Orchestration.md` §4.1）。カードの間はセッションをクリアし、次へ進む前に前のカードをコミットする。
新しいセッションでは「`docs-dev/DemoSiteTasks.md` の DEMO-0x を実行して」とだけ頼めば着手できるように書いてある。
**着手時にカードの「変更ファイルの想定」を確かめ、完了時に実際の件数と突き合わせる**（DoD 5）。

## 方針（決めたこと）

- **`src/` は一切変えない**。いつもどおり `dotnet publish` した Client.Web の出力を、公開用のスクリプトが書き換えて Pages に置く
- 画面から API への通信は **Service Worker（`demo-sw.js`）がブラウザの中で横取り**して答える。アプリからは普通に API と話しているようにしか見えない
  - `GET /api/...`：録っておいた応答（JSON）を返す
  - それ以外（POST / PUT / DELETE）：`400` の ProblemDetails で「デモ版のため保存できません。」を返す。画面は `ReadErrorAsync` でそのまま `<Notice>` に出す
- 応答は、**サンプル（`samples/master-csv`・`samples/actual-csv` の 01〜15）を取り込んだ一時サーバーを、ヘッドレスブラウザで全画面巡回して録る**。録画の結果はリポジトリに入れず、公開のたびに録り直す（DTO を変えたのにデモが古いまま壊れる、を起こさない）
- 公開は GitHub Actions。ガイド（Jekyll）とデモを1つの Pages 成果物にまとめて配置する

## 調べて分かったこと（2026-12-04）

- **認証は横取りだけで足りる**。起動時に `AuthService.InitializeAsync` が `POST api/auth/refresh` を呼び、応答の `TokenResponse.User`（`Roles`・`MustChangePassword`）をそのまま信じる。トークンの中身は画面側で読まない
  → Service Worker が `refresh` と `login` に、録画時の管理者の `TokenResponse`（`MustChangePassword=false`、`AccessToken` はダミー）を返せば、開いた瞬間にログイン済みになる。個別画面を URL で直接開いてもセッションが復元される
- API の呼び出しは `HttpClient`（WASM では `fetch`）経由のみ。SignalR・WebSocket は無い。CSV の出力は `js/app.js` の `downloadFile`（応答を base64 で渡す）
- 画面の API 呼び出しは約340か所、サーバーの GET は 135 本。クエリ付きの GET がある（`dashboard/trend?from=..&to=..`、`work-orders?page=..`、`inventory/stocks/options?q=..` など）
- 画面のルートは 32（うち `{Id:int}` 付きが7：`manufacturing-orders/{Id}`、`work-orders/{Id}/record`、`print/*`）。マスタ等のタブは URL を変えずボタンのクリックで切り替わる
- 下敷き：`build/Capture-GuideScreens.js`（空DBにサンプル 01〜15 を取込→承認・展開・差立→撮影）。CDP の扱い・落とし穴はメモ「ガイドの画面写真の撮り方」
- ガイドは、ブランチの `docs/` から Pages に出していた（GitHub 側の Jekyll ビルド＝`github-pages` gem。手元の Jekyll 4.4.1 とは版が違う）。**2026-12-04 に公開元を「GitHub Actions」に切り替えた。Pages を出すワークフローはまだ無いので、それまで `docs/` を変えても公開されない**（公開中のガイドはそのまま残る）
- `docs/404.md` が既にある（Jekyll のページ。`permalink: /404.html`、`base_href: true`）。デモの深いリンク対策はこれに足す
- 初期管理者は `build/Capture-GuideScreens.js` が `api/setup/initialize` で作る（空DBなら `--user`/`--password` で作成）。CI でも同じ流れで使い捨てのパスワードを渡せる
- 画面を開いたときに POST で読み取りをしている箇所があり得る（`audit-logs/purge` の `dryRun` など）。デモでは `400` になるので、録画で見つけて扱いを決める

## レビューで直したこと（2026-12-04）

- 公開元を切り替えたので、**ガイドだけを出す `pages.yml` を最初にやる**（DEMO-00 を新設。旧 DEMO-03 はデモの手順を足すだけになった）
- 深いリンク対策は新しい `404.html` を作らず、`docs/404.md` に足す
- .NET 10 の publish はファイル名に指紋（ハッシュ）が付くことがある。書き換えは出力を見てから、名前の完全一致でなく `blazor.webassembly` を含む `<script>` で探す
- 録った `TokenResponse` は `MustChangePassword=false` に直してから使う（初期パスワード誘導の画面に飛ばされないように）
- デモは検索結果に出さない（`noindex`）
- 巡回中に見つかった POST を一覧に出し、読み取りのもの（プレビュー等）は録った応答を返す対象に加えるか判断する

## 進み具合

| カード | 状態 |
|:--|:--|
| DEMO-00 ガイドだけを出す Pages ワークフロー（急ぎ） | 完了（2026-12-05。main の初回の実行で配置を確認） |
| DEMO-01 Service Worker と書き換えスクリプト | 完了（2026-12-04。手作りの応答で確認。結果は DEMO-01 の「やってみて分かったこと」） |
| DEMO-02 応答の録画スクリプト | 完了（2026-12-04。88画面×日英で応答214件・0.4MB、点検で漏れ0件） |
| DEMO-03 Pages ワークフローにデモを足す | 完了（2026-12-05。main の初回の実行で録画・点検・配置を確認。約26分） |
| DEMO-04 ガイド・Readme からの導線 | 完了（2026-12-05。公開版のガイドのトップからデモへのリンクを確認） |

---

## DEMO-00 ガイドだけを出す Pages ワークフロー（急ぎ）

公開元を GitHub Actions に切り替えたので、今は `docs/` を変えても公開されない。デモより先に、今までと同じガイドを Actions から出す。

**やること**
- `.github/workflows/pages.yml`：`main` への push（`docs/**` の変更時）と手動実行で
  1. `actions/configure-pages` → `actions/jekyll-build-pages`（`source: ./docs`。今までの GitHub 側のビルドと同じ `github-pages` gem なので、出力が変わらない）
  2. `actions/upload-pages-artifact` → `actions/deploy-pages`
  - `permissions: pages: write, id-token: write`、`concurrency: pages`（同時に2つ配置しない）
- `docs/_config.yml` の冒頭にある公開手順のコメント（「Deploy from a branch」）を、Actions から出す説明に直す
- 切り替える前の公開元は `main` の `/docs`（2026-12-04 に利用者に確認済み）
- ワークフローは `main` に入るまで動かない（`dev` で作っても、手動実行の欄も出ない）。`dev` → `main` に入れたら初回の配置を確かめる
- 配置後、ガイドのトップ・英語版・`404.html`・画面写真が今までどおり出ることを確かめる

**変更ファイルの想定**：2（`pages.yml` 新規、`_config.yml` のコメント）＋本書

**やってみて分かったこと（2026-12-05）**
- 最初の `main` での実行は「ワークフローが無効」で 0 秒で落ちた。ジョブの `env:` に `${{ runner.temp }}` を書いていた（`runner` コンテキストはジョブの `env:` では使えない）。最初のステップで `$RUNNER_TEMP` から `$GITHUB_ENV` に書く形に直して通った（#75）
- `configure-pages@v5`・`deploy-pages@v4` は Node.js 20 向けで、実行時に非推奨の注記が出る（Node.js 24 で強制実行されて動いている）。新しい版が出たら上げる

## DEMO-01 Service Worker と書き換えスクリプト

**やること**
- `scripts/demo/demo-sw.js`（Service Worker）
  - 対象は自分のスコープ（`<base>/api/`）への要求だけ。それ以外（`_framework/` 等）は素通し
  - 応答の表 `api-snapshot.json`（キー＝`メソッド パス?クエリ`、値＝状態コード・Content-Type・本文）を最初に1回読む
  - GET の引き方：①パスとクエリが完全一致 → ②クエリを外したパスで一致（日付範囲・ページ番号が違うときの代わり）→ ③無ければ `404` の ProblemDetails「デモ版には、この画面のデータがありません。」
  - `POST auth/refresh`・`auth/login`：録った `TokenResponse` を返す。`auth/logout` は `204`（ログイン画面に戻るが、何を入れても入れる）
  - その他の書き込み：`400` の ProblemDetails「デモ版のため保存できません。」。文言は `Accept-Language` が `en` なら英語
  - `install` で `skipWaiting()`、`activate` で `clients.claim()`
- `scripts/demo/demo-boot.js`：Service Worker を登録し、このページを制御し始めるまで待ってから `Blazor.start()` を呼ぶ（初回表示で、Service Worker より先に Blazor が API を呼ばないようにする）
- `scripts/Build-Demo.ps1 -BasePath /ParallelFactoryMES/demo/ -Snapshot <json> -Out <dir>`
  - `dotnet publish src/MesApp.Client.Web -c Release` → 出力の `wwwroot` を `<dir>` に写す
  - `index.html` を書き換え：`<base href>` をサブパスに、`blazor.webassembly` を読む `<script>` に `autostart="false"`（publish の出力を先に見て、指紋付きの名前でも見つかるようにする）、`demo-boot.js` を読み込む、`<meta name="robots" content="noindex">`、画面上部に「デモ版（見るだけ。保存はできません）」の帯（日英）
  - `demo-sw.js`・`demo-boot.js`・`api-snapshot.json` を置く。`TokenResponse` の `MustChangePassword` は `false` に直す
  - 深いリンク（`/demo/work-orders` を直接開く）対策：Pages はサイト直下の `404.html` しか使わない。既存の `docs/404.md` に「パスが `/demo/` 配下なら `demo/?p=<元のパス>` へ飛ばす」小さなスクリプトを足し、`demo-boot.js` 側で `history.replaceState` で戻してから起動する
- 動作確認：手で作った小さな `api-snapshot.json`（refresh と2〜3画面分）で、ローカルの静的サーバー（`npx http-server` 等）に `/ParallelFactoryMES/demo/` として置き、開く・遷移・登録ボタンでメッセージ・直開き・英語切替を確かめる

**変更ファイルの想定**：新規3（`demo-sw.js`・`demo-boot.js`・`Build-Demo.ps1`）＋`docs/404.md`＋本書。`src/` は0

**やってみて分かったこと（2026-12-04）**
- 実際の変更も上の想定どおり5ファイル（`src/` は0）
- .NET 10 の publish でも `blazor.webassembly.js` に指紋は付かなかった（`dotnet.native.<hash>.js` などは付くが、`index.html` からは読まれない）。圧縮前で約 10 MB
- 確かめたこと（`/ParallelFactoryMES/demo/` に置いた静的サーバー。`404.html` も同じ動きにした）：初回訪問で `/demo/masters` を直接開く → 404 からデモの入口へ → 元のパスに戻ってログイン済みで表示／タブの切替・一覧の表示／「登録」で「デモ版のため保存できません。」／英語に切り替えると、帯・保存できない旨も英語／クエリ無しの `api/locations` に、クエリ付きで録った応答が返る
- **Service Worker は録った応答を覚えたまま答え続ける**。応答を差し替えて公開し直しても、前の版の応答が出た。`Build-Demo.ps1` が応答とスクリプトのハッシュを版にして `demo-sw.js?v=<版>` で登録させ、版が変われば Service Worker ごと入れ替わるようにした（差し替え後に新しい応答が出ることを確認）
- **録っていない GET があると、その画面は「画面の読み込みに失敗しました」（ErrorBoundary）になる**（例：マスタ管理の最初のタブは `api/products?includeInactive=true` と `api/masters/csv/kinds` を呼ぶ）。中身の形（一覧か1件か）が分からないので、Service Worker 側で空の応答を作る代わりはできない。DEMO-02 の巡回で漏れを無くすことが大事
- 列挙型は文字列で返るが、手で作った数値でも表示できた（録画では実物を使うので気にしなくてよい）

**落とし穴の候補**
- 初回訪問は Service Worker の制御前にページが読み込まれる → `demo-boot.js` で `controllerchange` を待つ
- Blazor の圧縮済みファイル（`.br`/`.gz`）は Pages では使われないが、非圧縮でも読める。容量だけ確かめる

## DEMO-02 応答の録画スクリプト

**やること**
- `build/Record-DemoApi.js --url <一時サーバー> --password <pw> --out <json>`
  - サンプルの取込と承認・展開・差立は `build/Capture-GuideScreens.js` の処理を使い回す（共通部分を関数に切り出すか、先に walkthrough の準備まで流す）
  - 管理者でログイン → CDP の `Network` で `/api/` の GET と `auth/refresh` の応答本文を全部記録
  - 巡回：`@page` の32ルート（`{Id}` 付きはサンプルの実在 ID を一覧の応答から拾う）＋各ページのタブボタンを順にクリック＋日英の両方
  - 巡回の後、録った応答の一覧と「画面が呼んだのに録れなかった GET」を出す（後者が多ければ巡回の漏れ）
  - 巡回中に画面が送った POST も一覧に出す。読み取りのもの（プレビュー・`dryRun` 等）は録った応答を返す対象に加えるか判断する
- 日本語・英語で本文が違う応答（サーバー側で訳す文言を含むもの）は、キーに言語を足すか判断する。録って差があるものだけ分ける
- 応答に個人名・パスが入らないことを確かめる（サンプルだけのデータ。連携フォルダの欄などは空のまま）

**変更ファイルの想定**：新規1（`Record-DemoApi.js`）、`Capture-GuideScreens.js` の切り出しをするなら＋1〜2

**やってみて分かったこと（2026-12-04）**
- 実際の変更は新規1（`build/Record-DemoApi.js`）＋本書。`Capture-GuideScreens.js` は切り出さず、準備の手順（取込・承認・展開・差立・設備イベント）を写した（撮影の都合で変わるものと分けておくため）
- 初期管理者のパスワードは省けば乱数で作り、どこにも出さない（CI でもそのまま使える）。サンプルは 01〜15 に絞らず全部（実績 30 ファイル）を取り込む
- 巡回は 88 画面（`@page` の引数なし＋個別画面の全件）×日英。応答 214 件・0.4 MB（日英で本文が同じ 193 件は英語側を省く）。手元で約 10 分
- **画面を開いただけで書き込みを送る画面は無かった**。巡回中に止めた書き込みは、表のボタン（削除・無効化・承認など）を押したものだけ
- 録画中は CDP の `Fetch` で書き込みを 400 にして止める。表のボタンを押してもDBは変わらない
- `--check <デモの URL>` を足した：組み立てたデモを同じ順で巡回し、Service Worker が答えられなかった GET を一覧にして終了コード 1。**最初の版は漏れを見落とした**（読み込みに失敗した画面は要求を中断するので `loadingFinished` が来ない）。`responseReceived` で判定するよう直し、応答を1件消したデータで検出できることを確かめた。全データでは漏れ 0 件
- 残る制約：巡回で押すのは各表の **1行目** のボタンだけ。2行目以降の「編集」「詳細」などで個別の GET を呼ぶ画面は、デモで「読み込みに失敗」になり得る（パスが違うので Service Worker の代わりの引き方も効かない）。検索欄や日付の変更も同様。見た目の確認という目的では受け入れ、目立つものがあれば巡回に足す

**注意**
- 日付で決まる画面（ダッシュボード・期限切れ間近の在庫）は、録った日の結果が出る。見る日とずれるが、見た目の確認には足りるとする
- サンプルの時刻を変えたら、次の公開で自動的に追いつく（録り直すので）

## DEMO-03 Pages ワークフローにデモを足す

**やること**
- DEMO-00 の `pages.yml` の、ガイドのビルドとアップロードの間に足す
  1. 一時サーバーを起動（空の SQLite、使い捨ての管理者パスワードを生成）→ `Record-DemoApi.js` で録画 → `Build-Demo.ps1` で `_site/demo/` へ
  - 起動の条件に `src/**`・`samples/**`・デモのスクリプトの変更を足す
  - 録画か書き換えが失敗したらデプロイしない（前の版が残る）
- 録画スクリプトのブラウザは Edge 固定にせず、パスを引数で渡せるようにする（ubuntu ランナーの Chrome を使う）
- Jekyll の出力は root が所有者になることがある。`_site/demo/` に書けなければ別のフォルダに写してから足す
- 公開元の切り替えは済み（2026-12-04）

**変更ファイルの想定**：1（`pages.yml`）、DEMO-01・02 のスクリプトの引数調整で＋0〜2

**やってみて分かったこと（2026-12-04）**
- 実際の変更は `pages.yml` と本書だけ（スクリプトは `--browser` を DEMO-02 で持たせてあったので変えずに済んだ）
- 録画用のアプリは `dotnet run`（起動プロファイルの Development）で動かす。`--no-launch-profile` だと Production になり、Blazor の画面を配信しない（`MesAppHost` の `UseStaticWebAssets`）。データは `MESAPP_DATA_DIR` と `--Database:ConnectionString` の両方で一時フォルダを指す
- 点検（`--check`）は CI でも流す。漏れがあっても**警告だけ出して配置する**（デモの漏れでガイドの更新まで止めない）。録画・組み立ての失敗は配置しない
- 手元で確かめたこと：YAML として読める／CI と同じ `python -m http.server` で配信したデモ（`.wasm` は `application/wasm` で返る）に `--check` を流して漏れ 0 件
- 2026-12-05 の main の初回の実行（Actions の run 47481276875）で次をすべて確認した。build 25分48秒・deploy 11秒、点検は日英 88 画面とも漏れ 0 件。公開版で入口・`?lang=en`・画面の URL の直開き（404 経由）・デモ版の帯を確認
- （以前の）確かめていなかったこと：ubuntu の Chrome での録画、`jekyll-build-pages` の出力（root 所有）へ `sudo cp` で入れられること、Linux での `Build-Demo.ps1`（pwsh）と `dotnet publish`、所要時間（手元では録画・点検とも約 10 分）

## DEMO-04 ガイド・Readme からの導線

**やること**
- ガイドのトップ（`docs/index.md` と `docs/en/index.md`）と紹介ページから「デモを開く」のリンク。日英の両方（`GuideEnCheck.ps1 -Strict` を通す）
- `Readme.md` にデモの URL と「見るだけ。保存はできない」の注記
- デモの仕組みは本書に残す（`Spec.md` はアプリの仕様なので変えない。配布物の一覧にデモの節があれば一行足す）

**変更ファイルの想定**：4〜5（ガイド日英2〜4・Readme 1）

**やってみて分かったこと（2026-12-05）**
- 実際の変更は7ファイル（想定の5＋2）：ガイドのトップ日英（`index.md`）・紹介ページ日英（`intro.html` のボタン）・`Readme.md`、それに `demo-boot.js` と `docs/404.md` の手直し
- **アプリは保存された言語が無いと日本語で開く**（`MesCultures.Default`）。英語版ガイドから来た人が日本語の画面に落ちるので、`demo-boot.js` が `?lang=en|ja` を受けて `mesapp.culture` に入れてから起動するようにした（URL からは消す）。英語版のリンクは `../demo/?lang=en`
- **`docs/404.md` は `<base href>` にサイトの公開URLを入れる**（`base_href: true`）。DEMO-01 の飛び先は相対のパスだったので、公開URL（msmsrep.github.io）へ飛んでいた。本番では同じ場所なので気づかないが、フォークや手元では外へ飛ぶ。`location.origin` からの完全な URL に直した
- 確かめたこと：Jekyll でビルドしたガイドとデモを同じ静的サーバーの `/ParallelFactoryMES/` に置き、英語版の紹介ページ →「Try the demo」で英語のデモが開く／`/demo/inventory` を直接開く → ガイドの 404 → デモの在庫照会へ戻る／ガイドの他の 404 は今までどおり
- `GuideEnCheck.ps1 -Strict` は終了コード 1 だが、着手前（HEAD）から同じ（`google945c9170297c2f56.html` に英語版が無い、と出る。Search Console の確認用ファイルで英語版は要らない）

## 対象外

- 書き込みを画面に反映させる（ブラウザ内に状態を持つ）デモ
- 条件を変えた絞り込みの結果を正しく出す
- 録画を自動で日付に合わせてずらす
