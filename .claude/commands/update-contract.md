---
description: CSVの列・Webhook の本文を足したときに、外部との約束の基準ファイル（CsvContract.v1.json / WebhookContract.v1.json）を更新する
argument-hint: "[csv | webhook]"
allowed-tools: PowerShell, Bash, Read, Edit, Grep, Glob
---

対象: $ARGUMENTS

どちらも外部のシステムが当てにしている約束（Spec.md 3.8）。基準ファイルの更新で通るのは**追加だけ**で、
互換を壊す変更はこの方法でも通らない。通らないときは基準ファイルを手で直さず、変更のほうを見直す。

## CSVの列

- 新しい列は、省けば今までどおりに動く任意の列で足す。改名は以前の名前を `CsvColumnInfo.Aliases` に残す。
```powershell
$env:MESAPP_UPDATE_CSV_CONTRACT='1'
dotnet test tests/MesApp.Api.Tests --filter "FullyQualifiedName~MasterCsvTests.CSVの列の約束" -v q --nologo 2>&1 | Select-String -Pattern "error|Failed|成功!|失敗" | Select-Object -First 40
$env:MESAPP_UPDATE_CSV_CONTRACT=$null
```

## Webhook の本文

- data は `Core/Contracts/Integration/WebhookPayloads.cs` の型だけを使う（それ以外は発行が例外にする）。
```powershell
$env:MESAPP_UPDATE_WEBHOOK_CONTRACT='1'
dotnet test tests/MesApp.Api.Tests --filter "FullyQualifiedName~AuthTests.Webhookの本文の約束" -v q --nologo 2>&1 | Select-String -Pattern "error|Failed|成功!|失敗" | Select-Object -First 40
$env:MESAPP_UPDATE_WEBHOOK_CONTRACT=$null
```

## 仕上げ

`git diff tests/MesApp.Api.Tests/*Contract.v1.json` で足した分だけが増えていることを確かめ、変更と同じコミットに入れる。
