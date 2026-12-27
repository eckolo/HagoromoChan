# MGMT-111 共通例外ログ統合後のWindows実機回帰

- 目的: MGMT-91の共有診断の統合後、最後の瞬き比較修正を含むWindows実機の動作、および判明した既存失敗を解消した後の共通検査の全体合格を検証する。
- 根拠: 2026-12-27 JST、実Windows `84d6ff8ceb58094b59bfa0b5d2c18578a30f1c99` で独立5群の合格、例外・失敗・継続不能の出力を確認した。後続の瞬き同形式厳密比較・形式変換差分の説明ガード `45eb5aad26a13e19df519c0fa741d8147e5514f5` はWindows対象Releaseビルド成功（警告・エラー0）、実Windows再実行未了。既存のM33風とM110旧Markdownの実機失敗は未解決。
- 対象: 最新統合済み版の共通 `scripts/Test.ps1` でWindowsLayout.RenderedHistoryの8群・瞬きの8相情報・重大度・失敗ID・非ゼロ終了値の整合を確認する。Core/Runtimeの既存受入を維持し、関連修正が入ったときは実施可能な全検査を最後にまとめて行う。未実施・他の既知失敗を隠さない。
- 依存: MGMT-91統合後、次回の関連Windows実機確認に合わせる。全体合格の確定はM33の風残件とM110の折り畳み復帰の解消後。M105ほかの独立作業への着手を阻害しない。
- 対象外: 製品不具合の実装修正、テスト抑制や許容値の根拠ない変更。作業枝（予定）: `milestone/MGMT-111-post-merge-windows-regression`。
- 完了条件: 最新候補のWindows実測、3入口の全検査成功の記録、残件の解消確認、実機未実施と合格の明確な区別。結果を文書に固定し、管理マージを確認。
- 状態: 登録時点。実行待機。次回の関連実機確認でまとめて実行するため、今すぐ利用者に新たな操作を求めない。

### 2026-12-27 JST 関連実機確認の受領

- M105の固定候補 `b8d8f5e8440915c25c08afb80d68bc910529e50b` でWindows PowerShell共通入口を再実行。WindowsLayout build警告エラー0。StandardIdleBlinkの通常／新着×DPI1/1.25×半／完全閉じ全8相について `native/normalized outside=0, unexplained outside=0` を実測し、独立群PASS。最後のMGMT-91の厳密比較修正の実Windows未確認は解消した。LocalMotionResources・MotionPreviewCatalog・PreviewStartsUnrevealed・ComposerClipboardPaste・ThreadShortcutMouseReleaseおよびM105 ThreadSummaryHeaderもPASS（合計7群）。
- PreviewPoseAnchorsの風cell1/2の冠範囲差分723/128画素、ConversationLayoutの旧Markdown復帰失敗は再現した。詳細はM33/M110へ。全体は安全境界でCritical中断、FAIL exit1、未実行の後続判定と全入口の合格は主張しない。
- 実機確認を再度同一内容だけで依頼せず、M33/M110の既知残件を解消したのち最新統合候補で3入口全部を確認する。MGMT-111はこの全体判定まで未完了、M105以降の独立作業は妨げない。
