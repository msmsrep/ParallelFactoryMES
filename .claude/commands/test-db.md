---
description: 実DB（SQL Server / PostgreSQL）で API のテストを流す。DBに触れる変更（エンティティ・Configurations・LINQ・トランザクション）をしたときに使う
argument-hint: "[sqlserver | postgresql（省略時は両方）]"
allowed-tools: PowerShell, Bash, Read, Grep, Glob
---

対象: $ARGUMENTS

既定のテストは SQLite なので、型・照合順序・同時実行の違いは実DBでしか分からない。
テストごとに `mesapp_test_<guid>` を作って消す。環境変数はそのコマンドの中だけで立て、最後に必ず消す（残すと次のテストも実DBに向く）。

SQL Server（このPCの LocalDB。Windows認証なのでパスワード不要）:
```powershell
$env:MESAPP_TEST_PROVIDER='SqlServer'; $env:MESAPP_TEST_CONNECTION='Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=True'
dotnet test tests/MesApp.Api.Tests -v q --nologo 2>&1 | Select-String -Pattern "error|Failed|成功!|失敗" | Select-Object -First 40
$env:MESAPP_TEST_PROVIDER=$null; $env:MESAPP_TEST_CONNECTION=$null
```

PostgreSQL（18 は 5432、17 は 5433。パスワードは `%APPDATA%\postgresql\pgpass.conf` から読まれる）:
```powershell
$env:MESAPP_TEST_PROVIDER='PostgreSql'; $env:MESAPP_TEST_CONNECTION='Host=localhost;Port=5432;Username=mesapp_test'
dotnet test tests/MesApp.Api.Tests -v q --nologo 2>&1 | Select-String -Pattern "error|Failed|成功!|失敗" | Select-Object -First 40
$env:MESAPP_TEST_PROVIDER=$null; $env:MESAPP_TEST_CONNECTION=$null
```

失敗したら、該当クラスだけを詳細に流す。シェルの環境変数は次の呼び出しに残らないので、**設定・テスト・解除を1つのコマンドにまとめる**（設定を省くと SQLite で流れて通ってしまい、実DBの失敗を見落とす）。例（SQL Server。PostgreSQL は1行目を上のものに替える）:
```powershell
$env:MESAPP_TEST_PROVIDER='SqlServer'; $env:MESAPP_TEST_CONNECTION='Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=True'
dotnet test tests/MesApp.Api.Tests --filter FullyQualifiedName~<TestClass> -v n
$env:MESAPP_TEST_PROVIDER=$null; $env:MESAPP_TEST_CONNECTION=$null
```

接続できないときは、テストの失敗と区別して報告する（流せていないDBを「通った」と言わない）。
