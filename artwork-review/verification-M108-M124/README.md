# M108・M124 合同確認枝（M33自動発動は保留中）

独立候補 M124 b8e06989da6d89a3540895f022bdc1a2e5a3c575 と M108 3de6c94cc35d90e2fdd00c91b18432c1d38e79f0 を2親マージ。共通基点 5016b03c075eee1cc4fce5400d139d43e6582b1e。M33の先行候補、素材、明示単発確認、履歴証拠の取得、共通選択器とReaderの通常動作は残す。本人が目を回す仕草を保留としたため、合同確認枝のDesktopの実イベントでのみM33の自動候補（履歴急変/複数回答待ち）を選択前の可用性から除外する。履歴操作中のReader収納に必要な優先サンプリングは維持。明示単発 `confusion` は従来通り確認可能。独立2候補のコミットにはこの保留設定を含めない。本枝は同時のWindows実機確認用であり、mainへの一括マージはしない。

実機確認：既存のローカルリポジトリで `git fetch origin` → `git switch --detach origin/verification/M108-M124-natural-timing` → `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test.ps1`。候補を常駐実行する際は現行運用のインストール/実行環境に候補バイナリを反映したことを確認する（既存 `Update.ps1 -Target All` を必要に応じて使用）。左右の `Preview-Motion.ps1 -Motion peek-left / peek-right`、`work-research`、`work-transitions` と、実際の開窓クリック、確認済みReader調査での巻物動作を評価する。複数の回答待ちや高速履歴操作で目を回さないことも確認する。

合同候補のCore 140/140（保留試験1件追加）、Desktop/WindowsLayoutChecks/Launcher Windows対象Release各0警告0エラー。コンパイルした合同Coreから抽出した左/右peek 980/1480ms、work-research 40コマ12320ms、work-transitions 81コマ19100msは各独立候補のJSONとbyte一致。M124追加セルを含めた受入済み元3姿勢のRGBA完全一致と明暗APNG全露出、M108六atlas/32姿勢と明暗合成APNG121コマの完全復号を再検査した。M33保留試験では旧設定を有効にすると実際に条件達成で初動が準備される対照を置き、保留設定では両原因とも準備/確定不能、Reader収納・新着・開窓・明示単発は維持することを確認。実Windows/WPFの再生・本人の受入は未実施。
