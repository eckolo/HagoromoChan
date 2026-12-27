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

### 2026-12-28 JST 共通Core回帰の非決定性を分離・検査同期の修正

- 空タイトル検査前提の候補 `4e6a7bac830917c74a074c00e6e1bca912062e91` 固定版のAI側Core初回は125/126、exit1。失敗は `Core.CloudConversationChecks.ReaderGrantRevocation` の1580行、`NextWake()!.Value` でnullableに値がない。同一固定版の一度の診断再実行では126/126、exit0。製品側とCore検査コードは親mainから未変更であり、この反復結果は全体合格にも製品修正にも置き換えない。静的に説明可能な既存fixtureの非決定性であることを確認した。
- `CloudReadSession.EnumerateAsync` はcoordinator lock内で `CatalogComplete=true` を先に公開し、finallyの `CatalogRunning=false`、さらに `CloudReaderGateway.ScanAsync` の `RefreshPendingHistoryAsync` を経てからgatewayの `Enumeration` Taskが完了する。MailboxのCompletionも非同期continuationである。 `NextWake` はそのTaskの完了を観測した時点の仮想時刻から正常時5分後の `NextScan` を設定する。旧fixtureは一覧公開の完了だけを最大100回5ms待ってから `NextWake` を1回呼び、完了Taskの回収を確認せず10分先へ時計を進めていた。回収前に時計を進めた場合、先の時刻で初めて次期dueが設定されてwakeはnullとなり、今回の失敗を説明する。実Task終了と一覧公開を同一視しない。
- 検査のみ変更: 実gatewayの同一active scan Taskと次期dueを読取り専用のfixture照合で取得し、実応答を受理してそのTask終端を待つ。旧待ち上限0.5秒を維持し、処理再試行・タイムアウト緩和・製品コードの変更はしない。未完了scanにはdueがなく重複配送もないこと、固定時計のまま完了Taskが未回収であること、正規 `NextWake` でTaskを回収した瞬間に5分後のdueが設定されることを別々に検査。due直前1tickの負対照では起動なし、正確なdueで同一session・新しいrequest IDの `catalog_recent` を要求する。最近確認のTaskも応答後に同様に同期し、全体再走査要求を得た時点で時計を進めず正規 `NextWake` から即時開始・既観測行保持・認可失効での投影取り外しまでを従来どおり検証する。
- 変更範囲は `tests/HagoromoChan.Tests/CloudConversationChecks.cs` の当該fixtureと本記録のみ。候補を固定してCore全体・対象個別検査・Windows対象ビルドを確認する。実Windowsの全三入口は引き続き同一候補で共通スクリプトから確認し、未実行や不合格を隠さない。

### 2026-12-28 JST 完了予定記録（mainへのマージ・読戻し成立時に有効）

- 検証固定版: `aabefa767dbc4f0e898dda0be1f68582e8650e8e`（tree `86226a06e3e964797fcb9102ac2afc2f3e94e38a`）。分岐元main `fb07f464636c7138fb32492b6a31f954e10e0e48` と照合済み。空タイトルの実表示前提とCoreの実Task終端／due同期の検査のみ修正し、製品コード・素材・仕様は同一。前版 `4e6a7bac830917c74a074c00e6e1bca912062e91` のCore初回125/126（ReaderGrantRevocationのnullable.Value例外）、診断再確認126/126を両方記録したうえで、非決定的な旧検査前提を修正した。
- AI側の固定HEAD/treeを確認、SDK10.0.401・PowerShell7.4.22。Core126/126、対象個別 `Core.CloudConversationChecks.ReaderGrantRevocation` 1/1、Windows対象Release（Desktop・WindowsLayoutChecks）警告0／エラー0・exit0。Windows対象のビルドとWindowsでの実行は別検証。
- 本人のWindowsで選択指定なしの共通 `scripts/Test.ps1 -LogLevel Information` を同固定版で実行。3入口すべてビルド警告0／エラー0。Core126/126（ReaderGrantRevocation PASS）、WindowsRuntime1/1（Current-user control pipe）、WindowsLayout.RenderedHistoryの全12独立区間12/12、`PASS All (exit=0)`。旧検査中断後のクラウド会話・会話描画まで含めて `PASS cloud thread view`、`PASS conversation layout` を確認。検査のスキップ、許容値の緩和、失敗結果の隠蔽はなし。
- 独立検査の再確認: StandardIdleBlink通常／新着×DPI1/1.25×半／完全閉じの全8相でnative/normalized outside=0、unexplained outside=0。PreviewPoseAnchorsの風3相で固定頭頂・α変化は各0、額反応0/723/128（[M33](M33.md)の独立範囲）。M110の初回入力開示・同じプレス反復・fresh Up旧Markdown折畳み復帰、関連4検査も再合格。[M110](M110.md)の旧検査前提を含む残件が解消されている。
- 空タイトル旧検査の原因を実測で確定: 最新のみの状態は `anchor=shortcut-tail, pin=<空>, projected=[shortcut-older-thread,shortcut-tail], candidates/offered/actual=[shortcut-tail], title=[], shortcut=<none>`。実ボタンのfresh Upでは `anchor=shortcut-older-thread, pin=shortcut-older-thread, projected/candidates/offered/actual=[shortcut-older-thread,shortcut-tail], title=[], shortcut=shortcut-topic`。thread除去後は `anchor=shortcut-tail, pin=shortcut-older-thread, projected/candidates/offered/actual=[shortcut-tail], title=[], shortcut=<none>`。古いpinが残っても実際の対象は末尾だけで、消えたthreadに飛ばない。全状態でcomposerOpen/historyOpen=true。旧SelectLatestで両行可視を要求していたことが前提不一致であり、当初の目的である空タイトルから最下位の可視スレッドを拾う製品挙動と、可視スレッドがない場合の拒否がどちらも正しく成立した。 `PASS blank composer title` を確認。
- CoreのReaderGrantRevocationは実gatewayの初期scan・recent scanの個別Task終端、固定仮想時計でのTask回収と5分due、due直前負対照・到達正対照、同一sessionの新規request、full rescan即時・観測保持・認可失効の独立条件を全て通過。処理再試行や待ち上限緩和で旧非決定性を隠さない。
- 本IDは共通自動検査の全3入口の合格が目的。製品コード・素材が変更されていないため通常操作の追加受入は不要で、今回受領したログを未実施の手動操作・実サービスへの送受信・実際の別プロセス入出力の網羅確認に拡張しない。M33全体の混乱動作・状況選択等の未着手作業は別件。
- 最終候補では本記録とPROGRESSの該当行だけ更新。固定版の検査コード・製品コードが同一のため文書変更のみの再ビルドは省略し、静的に内容・差分・参照先と固定版との同一性を確認する。開発状態: 統合待ち（完了条件の実機検証済み）、実行状態: 当該検証終了。次はAIが最新main・作業枝先端を照合し、2親マージとmain読戻しを行う。成立後は本IDの追加作業なし。
