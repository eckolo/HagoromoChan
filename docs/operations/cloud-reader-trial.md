# クラウド会話読取接続の試験手順

既存SSP・通常プラグイン・トンネルをそのまま使う統合モードを今回の確認先とする。追加のトンネル、プラグイン、DBは不要。明示的なクラウド会話読取の認可がない状態では通常のDotの操作だけが動く。実際のChatGPTアカウント・権限・提供元履歴の完全性は未検証。試験中から全会話の本文を読むものではない。

## 既存接続で試す（採用候補）

1. 既存の正しいローカルプロファイルと確認済み候補コミットを確認し、通常のフル更新（`Update.ps1 -Target All`）を同じプロファイルで実行する。追加のトンネル・プラグイン・初期化スクリプトは不要。ツールとイベントの定義は使用許可の有無にかかわらず公開される。
2. 標準設定のまま通常起動すれば、ローカルAppData内の既存プロファイルの共有読取認可は自動初期化される（`CloudConversationsEnabled` の省略時も有効）。手動設定ファイル更新は不要。実際の提供元からの読み取りは検証済み読取イベントの登録まで始まらない。同期したくない場合に限り、既存の [起動設定プロファイル](../design/runtime-management.md#起動設定プロファイル) に `"CloudConversationsEnabled": false` を指定し、通常再起動する。既存の設定ファイルの他の項目は維持し、別アカウントを同じ範囲へ混ぜない。まず従来の通常SSP通信を確認する。
3. [OpenAI公式の既存カスタムMCP接続のRefresh手順](https://developers.openai.com/plugins/deploy/connect-chatgpt#refresh-metadata)に従い、ChatGPTのPluginsで既存HagoromoChanを開きRefreshを選択する。対象アカウントでRefreshがない、プラグインの削除・新規作成、トンネル設定や認証の変更を要求される場合はその場で進めず知らせる。既存プラグインIDと定義・購読の回復可能性は実環境で未確認。
4. 既存の通常発言・返信のツールと購読が変わっていないこと、新しく `get_pending_cloud_read`・`complete_cloud_read`・`stage_cloud_read_chunk` と `cloud.read.requested` が認識されることを確認する。通常 `message.created` を再登録しない。独立した読取イベント（後述）だけを追加し、初回は既存試験会話2件に限定する。通常通信が止まった場合はChatGPT内の羽衣ちゃんの会話へ連絡する。
5. 切戻しが必要なら通常の停止・旧版のチェックアウト・フル更新・起動を行う。ローカルDBは追加テーブル方式で、旧main→候補→旧main→候補の実中継試験で通常発言・返信、保存済み合成購読行の不変、合成クラウドキャッシュ保持を確認済み。実際のChatGPT側の定義・購読はバイナリの切戻しによって自動復旧すると保証できない。必要な場合は旧版起動後に同じ既存プラグインをRefreshし、既存通常購読の有効状態・受信を確かめる。実際の復旧手順が不明な場合は削除・再作成せず停止する。Windowsでの実起動・設定反映は未検証。

## 独立接続を使う以前の試験案（参考・通常は不要）

以下は別経路による試験を行う場合だけの記録。今回の既存接続の試験には使わない。

## 1. 独立した認可と準備

- 試験は元の `message.created` の購読や通常の `hagoromo` トンネルをそのまま残す。元のトンネルの設定・APIキー・プラグイン・既存履歴を削除、再設定しない。
- 対象作業枝・確認コミットをチェックアウトし、指定データプロファイルが既存の正しいローカルAppDataであることを確認する。独立認可ファイルを次の手順で先に準備し、その後に通常のフル更新を行う（Relay／Contractsが変わるためDesktop単独更新は不可）。これにより候補版の自動起動時点で認可ファイルが存在し、余分な再起動は不要。
- 次のコマンドで指定プロファイルの独立認可ファイルを1回だけ作成する。例の `thread-preview` は現在使用するプロファイル名に合わせ、標準プロファイルなら `-Profile` を省略する。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Initialize-CloudReaderGrant.ps1 -Profile thread-preview -ConnectionMode independent
```

準備後、同じプロファイルで通常の `Update.ps1 -Target All` を実行する。既に更新済みなら認可ファイル準備後に通常再起動するだけで、再ビルドは不要。別案として `Update.ps1 -Target All -NoStart` → 初期化 → 同じプロファイルの `Start.ps1` でも起動は1回。

このコマンドは既存の通常接続キーや購読を更新しない。追加ファイルには独立したランダムな通信キーと、利用者が今回の認可対象アカウントに結び付ける不透明なローカル参照範囲だけを保存する。参照範囲文字列は提供元アカウントの認可証拠ではない。別アカウントには同じファイルを再利用しない。ファイルをチャット、Git、同期共有領域へ転記しない。削除・改変された場合は接続を無効化し、旧スコープの表示を隠す。接続先の変更は再認可し、新規の範囲を使用する。

## 2. 既存とは別の公式 Secure MCP Tunnel

既存READMEの [公式トンネル手順](../../README.md#2-公式トンネルを用意する) と同じ方式を用いる。ただし新規トンネルID、別名 `hagoromo-reader`、別の試験用プラグインを使用して、既存とは分離する。アカウント／組織／ワークスペースは利用者が許可する試験対象と一致させる。トンネルのアクセス制御が実際の認可境界であり、認可ファイルがこれを代替するものではない。

管理版が候補をフル更新・起動済みである状態で、別PowerShellから対象と同じデータプロファイルを選び、実在する新規トンネルIDを使う。キーは公式の操作で入力し、ログやチャットに出さない。以下は既存の pinned tunnel-client で利用する候補手順。Windows上での実行は未検証。既に同名の独立プロファイルが存在する場合は新規初期化を繰り返さず、対象を確認する。

```powershell
. .\scripts\Runtime.ps1
$env:HAGOROMO_DATA_DIR = Get-HagoromoRoot 'thread-preview'
$relayExe = (Resolve-Path (Join-Path $env:HAGOROMO_DATA_DIR 'app\Relay\HagoromoChan.Relay.exe')).Path
$mcpCommand = '"' + $relayExe + '" --cloud-reader-stdio'
$env:CONTROL_PLANE_API_KEY = [System.Net.NetworkCredential]::new('', (Read-Host 'Independent reader tunnel runtime API key' -AsSecureString)).Password
tunnel-client init --sample sample_mcp_stdio_local --profile hagoromo-reader --tunnel-id YOUR_NEW_TUNNEL_ID --mcp-command $mcpCommand
tunnel-client doctor --profile hagoromo-reader --explain
tunnel-client run --profile hagoromo-reader --mcp.stdio-send-initialized-notification=true --health.listen-addr=127.0.0.1:0
```

標準プロファイルの場合は `Get-HagoromoRoot` の引数を省略する。実際のアプリのデータディレクトリと中継先を必ず一致させる。通常のLauncherが管理するトンネルとは別の試験用プロセスであり、同じプロファイル名やトンネルIDは指定しない。試験終了後にこのプロセスのみ停止する。以前の独立試験版では別読取購読の登録はメモリ内だった。現在の実装では同一認可・有効期限内の検証済み読取購読だけを別テーブルから復旧し、新セッションで再確認する。実提供元側の復旧は別途確認する。既存Dot購読の再登録は不要。

ChatGPTのカスタムMCPサーバーとして別の試験接続名で追加し、上で作ったトンネルを指定する。試験接続のツールが `get_pending_cloud_read`、`complete_cloud_read`、`stage_cloud_read_chunk`、イベントが `cloud.read.requested` だけで、`reply`、`send_message` 等を持たないことを確認する。元のHagoromoChanの接続は変更しない。

## 3. 初回の試験範囲と応答契約

まず既存の試験Chat／Work各1件だけに限定して読取担当を動作させ、通常会話の手動送信・新規作成・移動をしない。購読条件は `cloud.read.requested`、`channel_id=hagoromo-cloud-reader`。イベントはセッションIDと操作IDだけの起床情報であり、ユーザー発言や本文を載せない。専用接続の `get_pending_cloud_read(session_id, operation_id)` を使い、返った `operation` の完全一致と種別・範囲を照合してから正規の取得を行う。

- catalog／catalog_recent（新版の最近の更新範囲確認）: 正規の会話一覧で `product` がクラウドChat／Work、`threadId` が正規会話IDに対応しているものだけを許可範囲内で返す。提供元カーソルをそのまま使い、短い／空ページでも後続がある場合は継続する。初回試験では対象の2件以外を返さない。会話名、プロジェクト名、最新実発言日時が取得不能なら null／未確認。更新日時から最新発言日時を作らない。
- history: 正規の会話ID・発言ID・実発言日時と版・作者・ページ境界とカーソルが確認できる可視履歴のみを返す。本文省略のある実在発言は `bodyComplete:false,text:""`、提供元から実際に受け取った断片のみ `bodyPreview` として明示し、完全本文を捏造しない。アシスタントの確定状態が不明な場合は `finalAssistantAnswer:false,finalityKnown:false`、明示非最終なら `finalAssistantAnswer:false,finalityKnown:true`、最終確定の根拠がある場合だけ `finalAssistantAnswer:true`。ユーザー発言は `finalAssistantAnswer:false`・finalityKnownはnull。本文の省略・最終性の不明と、識別済みの記録範囲の取得を区別する。発言ID・正規ページ境界が取得不能なら `unavailable`、正規アクセス拒否なら `not_authorized`。元のoperation.historyEvidenceVersionが2のときだけこの新方式を使用する。旧版（当該項目がない／null）の完全性契約には新方式を送らず、不完全な行はunavailableとする。実際の試験Chatには省略フラグ、Workにも最終フェーズが識別できない場合がある。

- 回答は `complete_cloud_read(session_id, outcome)`。outcome は元の operation を変更せず完全に含み、state は available／unavailable／not_authorized、catalog と history はどちらか一方の型のみ、失敗時は両方 null。成功ページの型は [CloudConversation.cs](../../src/HagoromoChan.Contracts/CloudConversation.cs) と [CloudReadSession.cs](../../src/HagoromoChan.Relay/CloudReadSession.cs) の定義に従う。期限切れ・別セッション・別範囲・異なる内容で再試行しない。長大な完全ページは `operation.resultChunkVersion:1` の明示と `stage_cloud_read_chunk` の定義がある場合だけ、[クラウド同期の分割受渡し仕様](../design/cloud-conversation-sync.md#3-過去履歴と最新履歴)に従う。元outcomeをUTF-8 JSON化、SHA-256を計算、接続と操作の元IDで最大144 KiB（最後のみ短い）のバイト列を順番に無パディングbase64urlで渡す。最終の `completed:true` のみ結果受付を意味する。短い結果は従来のcompleteを使用し、本文が提供元で省略された場合は分割で補完できるとはみなさない。

試験成功判定は1) 独立イベントの署名付き実配信、2) 正規取得したメタデータのSSP既存一覧での表示、3) 選択履歴要求と証拠が揃う範囲の本文表示、4) 元のDot返信と購読の不変を区別する。全アカウント名称補完、増分同期、未読、実際のWork最終回答の完全取得、Windows描画、本番運用・M05完了を試験の疎通だけで判定しない。
