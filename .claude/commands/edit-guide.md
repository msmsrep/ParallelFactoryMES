---
description: ユーザーガイド（docs/）を直すときの手順。日英の同期・用語・点検・Jekyll での表示確認
argument-hint: "<直す内容>"
allowed-tools: PowerShell, Bash, Read, Edit, Write, Grep, Glob
---

直す内容: $ARGUMENTS

1. 日本語版 `docs/<ページ>` を直し、**同じコミットで**英語版 `docs/en/<同じファイル名>` も直す（片方だけ古くなるのを防ぐ）。
   工場模型の英語の文言は `docs/assets/tour/scenes.en.js`。
2. 画面のボタン名・項目名・区分値・メッセージは、`*.en.resx` の訳と一字一句合わせる（画面と手順書の表記がずれると操作できない）。
   英語版に日本語のまま残す行には `<!-- 訳さない -->` を書く。ほかの決定事項は `docs-dev/GuideEnPlan.md`。
3. 点検する（取りこぼしがあれば終了コード 1。CI でも流れる）:
   ```powershell
   ./scripts/GuideEnCheck.ps1 -Strict
   ```
4. Jekyll でビルドして表示を確かめる。出力はリポジトリの外に出す（`docs/_site` を作らない）:
   ```powershell
   jekyll build -s docs -d "$env:TEMP\mes-docs-site"
   ```
   手動で見るための `jekyll serve` は Readme.md の「ユーザーガイドの確認」。
