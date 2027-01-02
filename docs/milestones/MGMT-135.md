# MGMT-135 テスト例外の重大度別サマリ・詳細ログ

## 定義

- 目的: 閉じた自動テスト実行の診断から例外内容を失わず、ログレベルの選択だけで再現時の調査を行えるようにする。
- 対象: 共通 `scripts/Test.ps1`、Core/WindowsRuntime/WindowsLayout共通 `tests/Shared/TestDiagnostic.cs`、既存検査 `Core.TestDiagnostics`、運用文書。
- 対象外: SSP製品の実行時ログ、業務データ・認証情報・例外Data・実環境変数の出力、テスト判定・選択・実行順・製品機能の変更、M33実通信の再実行。
- 依存: MGMT-91、MGMT-69、MGMT-131、Git格納規約MGMT-134。
- 作業枝: `milestone/MGMT-135-test-exception-detail`。分岐元 main `d2d0e0892dda7050bbadc602453298f71b746d05`。
- 担当: AI。2027-01-02の利用者指示（閉じたテスト環境では例外サマリをWarning/Error/Critical、スタックをDebugで表示。調査のための個別改修・手動切り抜き回避）。

## 経緯と完成条件

固定M33診断版 `4d8ee2fde072bcc6253d7cb57590ad0c82d5b7c5` の実Windows全検査はCore158/158・WindowsRuntime1/1・全ビルド合格、WindowsLayoutのConversationLayoutでnative exit=-2146232797、stderr 4538文字のみ、原因は未確認。失敗した検査だけTraceで再実施したところ20/20、build/run exit0、PASS WindowsLayout.RenderedHistory。前の失敗は消去・合格扱いせず、再現できなかった記録として保持する。該当描画検査/履歴UI/共通runnerの4ファイルは直前実機PASS版およびmainと同一だった。これらの観測から描画コードの原因を断定しない。今回の本IDは原因そのものの修正ではなく、将来の調査情報の改善である。

| ID | 条件 | 確認方法 | 結果 |
| --- | --- | --- | --- |
| AC-01 | 例外型、HRESULT、メッセージ、内部・Aggregate例外のサマリを捕捉重大度で表示、スタックはDebug | Core.TestDiagnostics、負対照 | 合格 |
| AC-02 | native stderrの短い抜粋をWarning/Error/Critical、全非空行をDebug、PowerShell捕捉のscript stackもDebug | 共通runnerの合成子プロセス、build失敗、起動結果欠落 | 合格 |
| AC-03 | 全7レベルで合否・失敗ID・終了値、独立続行を維持。診断が結果行を注入しない | 合成runnerのstdout/ stderr対照、実Core | 合格 |
| AC-04 | テスト専用。製品無変更、Git格納LF、過去の検査合否保持 | 差分、Core・Windows対象ビルド | 合格候補（実Windows実行は次回通常検査） |

## 実装と検証

- 複数行の例外メッセージはサマリでは1行化し、スタックやnative stderr各行には必ず独立したDEBUG等のprefixを付ける。native stderrは結果parserに流さない。終了値とstderr文字数の従来診断も保存する。非標準外部出力の意味は推定しない。短い抜粋は最初の非stack相当行最大4、1行最大1024字。完全な非空行はDebugで確認可能、空行は省略。Exception.Data・環境全体・製品ログは新たに出力しない。
- .NET SDK 10.0.401、PowerShell 7.4.22、羽衣ちゃんのコンピュータ。main treeから取得した対象ソース・埋込素材205件のGit blob照合済み。Core142/142、対象Core.TestDiagnostics 1/1。実共通Test.ps1 -LogLevel InformationはCore142/142、Windows2入口を明示SKIP、PARTIAL exit0。Linuxのみのbuildでは `-m:1 -p:UseSharedCompilation=false` を検証用に指定。製品用scriptに引数を埋め込まない。
- Windows対象Desktop/WindowsLayoutChecks Release cross-build警告0、エラー0。実Windowsの今回の新ログ処理は未実施。次回通常のWindows共通検査で自然に確認し、妥当な既実行検査を再要求しない。
- 独立合成dotnetプロセスとPowerShell実runnerでTrace/Debug/Information/Warning/Error/Critical/None全7段階のRUN/PASS/FAIL/FAILED TEST/exit1同一。stderr中の偽TEST-FAILを判定へ流さない。回復Warning、既知失敗Error、原因不明終了Critical、完全stackはDebug、None診断0。build失敗後の後続検査継続とPowerShell例外・script stackを検証。nativeサマリ省略、DebugをInformationへ誤変更、managed Message省略の3負対照は失敗。元byte復元後、7レベル・追加2対照・Core142/142合格。
- main統合判断: テスト／管理のみ、ユーザーの合格済み演技やM33固定試験には変更なし。新ログ仕様の実Windows確認は実際の初回異常時または次回通常検査に残す。統合の成否・固定SHAはGit履歴と読戻しで確認する。
