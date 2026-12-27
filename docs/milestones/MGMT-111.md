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

### 2026-12-28 JST 依存残件解消後の全体回帰の着手

- 本人の順次実施依頼に従い、最新main `fb07f464636c7138fb32492b6a31f954e10e0e48` を分岐元とする。M110は統合済み、M33については全体でなく風の固定頭頂検査残件のみ統合済み。固定 `64e8ae59e72c814f1ca5338f4e1de0561c385775` の実Windowsで独立11区間合格、PreviewPoseAnchorsおよびM110のMarkdown returnと関連後続4検査が合格。残る空タイトル時のスレッド選択検査で `Program.CheckConversationLayout:2321`、Critical中断（全体exit1）。これより先の検査は未到達。
- [M110の記録](M110.md) の静的証拠に従い、M101確認版 `6275adc421a8ea6cfbcf5a9e6befc31b0b816187` の旧合成fixtureと現在の実装を照合。旧M101の `SetLatestAnchor` は末尾をアンカーとし、当時の `RenderHistory` は `Skip(first)` から表示範囲を作る。現行 `PlanHistory` も同じ。旧試験は履歴追加後に `SelectLatest` を呼ぶだけで先行thread付きカードと末尾unthreadedカードの両方を実表示に要求するため、可視スレッドを拾うという目的と矛盾する。M110修正で露出した後段の旧前提に由来する可能性が高いが、当時の各論理項は未採証であり実Windowsの診断で確かめる。
- 候補の変更はWindowsLayoutChecksの当該合成前提と診断だけ。旧 `SelectLatest` 直後を負対照とし、同日時・seq700/701の二行が履歴に存在しつつ末尾だけ候補・提示・実配置され、空タイトル・選択先nullとなることを明示検査する。次に入力窓と履歴が開いている状態でM110にて確認済みの実ボタン入口のfresh Upを入力し、先行カードのアンカー／ピン、両カードが候補・提示・実配置されること及び順序を先に独立確認する。そのうえで空タイトルで最下位の実可視スレッドを選ぶという従来の判定を維持し、thread除去後の空タイトル・選択先nullも検査する。各段階のアンカー、ピン、全投影行、描画候補、提示と実配置行、タイトル、選択先と窓状態をInformationに記録。旧前提のまま進める・候補にしかないスレッドへ誤って飛ぶ実装・Upを省略する試験は各独立条件で失敗する。私有アンカーや可視フラグを書き換える試験の代替ではない。
- この後の未到達区間はクラウド会話のメタデータのみの一覧・初期取得待ちと確認時の要求、正規取得済み本文／未読・表示状態、欠損ありの前頁要求、同一セッションの復帰と操作介入の拒否、認可切替と不正な再紐付けの拒否、範囲外未読の正規アンカーへの到達、日時欠落の大規模カタログを対象に、現在の `DesktopPanels.CloudConversations.cs` の検証条件・要求境界・世代処理と照合した。本候補時点で追加の確定した前提不一致は見つからず、別件の判定・許容値・検査順序は変更しない。未実行結果は合格扱いにせず、実機で新規製品問題なら別IDへ分離する。
- 実行状態: 旧合成fixtureの修正候補を検証中。共通スクリプトのレジストリ `scripts/TestSuites.json` を維持し、Windowsでは選択指定なしの `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test.ps1 -LogLevel Information` を使用。Core、WindowsRuntime.ControlPipe、WindowsLayout.RenderedHistory の三入口の実測と全体exit0を確認する。独立区間の継続と依存区間の安全中断を維持し、検査結果を隠さない。製品・利用者データ・購読の変更なし。固定候補のCoreおよびWindows対象ビルドを先に確認してから、本人に実Windowsの全入口確認を依頼する。
