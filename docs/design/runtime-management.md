# 起動・終了と実行環境の仕様

日常利用は単一のアプリケーションとして起動・終了・再起動する。通常起動はビルドしない。接続状態の表示とプロセス管理は分離する。

## 1. 責務

HagoromoChan.exe（Launcher / WinExe、通常ウィンドウなし）がDesktop、Relay、公式tunnel-clientを所有する。stdioアダプターはtunnel-client自身が起動・監視する。既存のRelayとstdio、SQLite、HTTP、MCPイベント・返信の責務は維持し、外部通信方式を変更しない。

- ローカルデータディレクトリのlauncher.lockで管理アプリを一意にする。既存desktop.lock、relay.lockとポート48732を調べ、旧版・他のプロセスを勝手に取り込まない。
- 同一Windowsユーザー限定の名前付きパイプで、停止・全体再起動・Desktop単体再起動・Tunnel単体再起動の固定コマンドを受け付ける。データディレクトリからパイプ名を導出。コマンドは1バイト、受付応答も1バイト、時間制限付き。任意コマンドや本文・キーを渡さない。
- 子プロセスを個別の匿名Job Objectに属させる。CreateProcessWのSTARTUPINFOEX、PROC_THREAD_ATTRIBUTE_JOB_LISTで生成時に所属を確定。PROC_THREAD_ATTRIBUTE_HANDLE_LISTで継承ハンドルを標準入出力用に限定。KILL_ON_JOB_CLOSEを設定して異常終了時の残留を抑止する。Windows 10以降のAPIを使用する。所有外のプロセスに対するTerminateProcessや名前による一括停止は行わない。
- Windowsログオフ・シャットダウンはSessionEndingから停止を要求する。OS側の終了期限により正常停止を完了できない場合もあり、Job Objectは最後の手段である。

## 2. 起動・停止

通常起動: 配置・多重起動・旧プロセス確認 → Relay起動 → /healthの管理セッション一致・応答確認（上限20秒） → 設定済みならTunnel起動 → Desktop起動。トンネル準備を待たずDesktopを利用可能にする。Relay自体の起動失敗・ポート競合は処理を止めて通知する。未設定またはトンネル異常時はDesktop/Relayを動かし、状態枠で示す。

通常終了: Desktopへの停止イベント（新規送信を停止、既存の受理確認用ファイル・位置設定を保存）→ Tunnelの専用コンソールへCtrl+C（全参加PIDのJob所属を照合）→ そのJob全体の空確認（stdioを含む）→ Relayへの停止イベント（ASP.NET Core StopApplication、SQLite解放）→ 全Job終了確認 → Launcher終了。通常のGUI「終了」は全体終了。「再起動」は同じLauncher内で全体停止後に起動し直す。Alt+F4等でDesktopが終了した場合も全体停止する。個別開発起動の場合に限りGUI終了はDesktopのみ。

正常停止をDesktop 8秒、Tunnel 12秒、Relay 20秒まで待ち、超過時のみ所有Jobを終了して追加5秒確認する。自動再起動ループは設けず、Relayが異常終了したらTunnelを停止してDesktopに異常表示する。トンネルが異常終了した場合も状態表示・再起動を提供する。受付済み／結果不明の送信は既存の冪等性・pending-message.jsonを維持する。未送信の下書きの永続化は従来対象外であり、再起動前には注意する。購読やDBを削除・再登録しない。

## 3. 設定・接続状態

現行の公式tunnel-client 0.0.21（ユーザー実機: 714f2d67844b660af25754f1d19b0360b346b13b）を前提とする。既存hagoromoプロファイルのファイルを読み、配置済みRelay.exe --mcp-stdioをコマンドに上書きする。2026-11-25、ユーザーは --mcp.stdio-send-initialized-notification=true で購読成功を報告。管理起動に固定し、既存プロファイルは編集しない。Configure.ps1は明示 -ProfileFile がない場合に公式クライアント自身の profiles list --json を利用して既存hagoromoのパスを解決する（PowerShellの $HOME を用いた推定は行わない）。見つからなければ設定保存前に停止し、新規プロファイルを作成しない。Configure.ps1が実行ファイルの絶対パス、SHA256、バージョン、プロファイルの絶対パス、ログレベル、WindowsユーザーのDPAPIで暗号化したruntimeキーをlauncher.jsonに保存する。実行ファイルが変更された場合は明示的な再設定を要求する。別バージョンは明示オプションと互換性確認が必要。キーはトンネル起動の環境変数だけに渡し、Relay/stdio/Desktopに不要なOpenAIキーを渡さない、または起動時に消去する。キーはGit・引数・診断ログに書かない。平文HTTPログは無効化する。OSユーザー自身のアクセス権は信頼境界であり、同じユーザーによる読み取りを防ぐものではない。

管理状態はruntime-status.jsonに一時ファイルから置換して記録。セッションIDと観測時刻が一致・新鮮な状態のみ表示する。Relayの管理セッションに一致する/health、Tunnelのループバックreadyz、各PID、起動・停止・異常を区別する。トンネルのreadyzはクラウド側購読成立・Dot実行の証明ではない。ローカルの購読状態と新着状態は別々に表示する。右クリックの「接続状態」と状態窓のボタンで同じ枠を展開・縮小する。履歴カードと同様、ボタンは展開領域の上に置き、展開時は⌄、縮小時は⌃を表示する。健康状態でも明示的に表示可能。右クリックのスタートアップ登録項目は追加しない。状態枠は展開・縮小とも羽衣ちゃん本体の実表示幅と一致させ、上下配置では左右端を揃える。キャラクターのサイズ・位置による従来の空き幅の閾値は廃止する。本文の改行・折り返しに応じて高さを決め、開いている会話領域を覆わない近接配置を優先する。両方が収まらない場合は状態枠を一時的に隠し、既存の右クリックから詳細コピー等を利用できるようにする。

## 4. 配置・更新

通常の配置先（別データディレクトリを指定しない場合）:
- %LOCALAPPDATA%/HagoromoChan/app/HagoromoChan.exe
- app/Desktop/ と app/Relay/（別のpublish成果物）
- 同じデータディレクトリ直下の既存DB、pending-message.json、desktop-ui.json、relay.token、launcher.json、locks、runtime-status.json、logs/
- トンネル本体とプロファイルは既存ユーザー管理の絶対パスを参照。自動ダウンロード・アップグレードしない。

Build.ps1は新規app-stage-*にpublishし、通常起動はビルドしない。Update.ps1はビルド成功後に管理アプリの停止を要求し、launcher.lockとdeployment.lockで多重更新・起動と競合しないようにし、旧appをapp-previous-*へ退避、配置候補をappへ移動する。移動失敗時は旧appに戻す。旧配置は保持して手動復旧可能にする。DB・購読・鍵はappの外にあるため変更しない。Desktop-onlyは共有入力指紋が一致する場合だけLauncher/Relayの既存成果物をコピーしてDesktopをpublishする。配置時は安全のため全体を止めて切り替える。Desktop単体再起動はビルドなしで実行可能。Git更新はユーザーが明示的に行い、Update.ps1はGitを変更しない。

Startup.ps1は標準ユーザーのスタートアップフォルダーにHagoromoChan.lnkを明示的に登録／解除する。タスクスケジューラ、サービス、管理者権限、トンネル個別登録は使わない。通常起動と同じ固定exeを指す。検証用カスタムデータディレクトリはスタートアップ登録の対象外。Windows側のStartup Appsの無効設定は尊重する。

トンネル本体・既存プロファイルはユーザー管理とし、自動で取得・更新しない。管理外のプロセスは終了させない。アプリの使用と更新の操作は [Windowsで起動する](../../README.md#windowsで起動する) を参照。


## 起動設定プロファイル

- 手で調整する設定は、Windowsユーザーごとの固定の `%LOCALAPPDATA%\HagoromoChan\settings\appsettings.json` にまとめる。配布するひな型は [appsettings.json](../../config/appsettings.json)。既存の無指定起動で設定ファイルがないときは従来の動作を維持し、新規設定の導入や既存ファイルへの上書きは自動で行わない。
- 引数なしは共通ファイルのみ。`--profile <name>`（PowerShell の起動・更新・制御では `-Profile <name>`）は同じディレクトリの `appsettings.<name>.json` を読み、指定項目を上書きする。省略した項目は共通値を使う。保存先も同じ規則で、用途やプロファイル名で分岐しない。指定した差分ファイルが存在しない、または不正な場合はエラーにする。
- `AttachmentsEnabled` は添付機能の設定（JSONの真偽値、省略時は `false`）。共通と差分ファイルの継承規則は他の項目と同じ。変更はアプリ全体を終了し、通常起動し直して反映する。設定を無効にしても紐付け済み原本は削除しない。許可された相手との転送可否は[添付仕様](message-attachments.md)に従う。
- `DataDirectory` は保存先の絶対パスまたは設定フォルダ基準の相対パス。状態表示には選んだプロファイルと参照ファイル、DBの実効パスを表示する。値を変えたときは再起動で反映する。起動・更新・制御には同じプロファイルを指定する。設定ファイルがある場合、利用者環境の `HAGOROMO_DATA_DIR` で上書きしない。既存の無指定・設定未導入時の互換用と、管理子プロセスへの解決済み保存先伝達は別扱い。
- 自動保存される端末状態と既読、DB、キー、暗号化済みトンネル情報は手動設定に入れない。データを分けても同一ポートを使用するため並行起動は対象外。
