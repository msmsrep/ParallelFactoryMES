---
description: やりたいことからタスクカード（Orchestration.md §4.1）を生成する
argument-hint: "<やりたいことを1〜2行で>"
allowed-tools: Read, Grep, Glob, Bash
---

依頼: $ARGUMENTS

`Orchestration.md` §4.1 のタスクカードを作る。**実装はしない。カードを出力して止まる。**

## 手順

1. `docs-dev/CodeMap.md` を読み、該当する業務行から対象ファイルを特定する。
2. 足りない分は検索し、設計の選択肢や受入条件を決めるのに要る箇所は読む。
3. 関連する仕様は `Spec.md` を grep して節番号を特定する（全文を読まない）。業務Noは CodeMap の該当行から取る。
4. `src/MesApp.Infrastructure/Migrations/**` は参照しない。

## 出力

```
## タスク: <ID> <一行要約>
- 目的 / 背景:
- 変更対象: <確定したファイルパス。未確定は「調査で確定：<調査範囲>」と明記>
- 変更禁止: <既存API契約 / Migrations / 触ってはいけない領域>
- 受入条件(DoD): <機械的に検証できる形で。ビルド・テスト以外の固有条件を書く>
- 参照: Spec.md §x.y / MES.md No.X-XX-XX-XX / docs-dev/CodeMap.md の該当行
- effort: low / medium / high / xhigh（Orchestration.md §3.4 の表から選ぶ）
```

## 自己チェック（出力の最後に1行で）

- 単独でコミットでき、テストが通る単位が2つ以上入っている → 分割案を併記する。
- 人に決めてもらう選択が残っている → 選択肢と推奨を書く。
