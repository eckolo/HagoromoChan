# 他アシスタントとの依頼・結果連携

## 適用範囲と現状
2026-12-30 JST。初期運用は利用者の Windows PC と SSP Relay が稼働していることを前提とする。既存 M81 の公開情報検索、文鳩（Grok Bot）の手動・定時 Dropbox プラグイン書込が独立に確認済みである。ここでは本人による毎回の指示貼付をなくすための正規の双方向経路を設計する。既存会話・他 Chat/Work・Dropbox の一般アクセスを外部に拡張しない。主枝 5d6a7740a5bdc39ff720b2f1c98b77582f1a8823、作業枝開始 f8d58e1783b4c303fa49154dc89af149664a4b1d を参照。AWS は後段であり、今回の構成には含めない。

## 調査結果（公式仕様と現行コード）
| 項目 | 確認できた仕様 | 未確認・扱い |
|---|---|---|
| Grok Bot 起動 | [Routine triggers](https://docs.grok.com/grok-bot/routine-triggers#webhooks) にて認証付き POST と JSON body、HTTP 200 は受付であり実行完了ではない。フィルタ不一致でも受付となり得る。 | 利用アカウントでの登録、正規 URL と payload の実際の受渡し、実行・書込み承認は一回限りの試験で確かめる。 |
| Grok Bot MCP | [MCP support](https://docs.grok.com/grok-bot/mcp) にて remote Streamable HTTP、静的 Bearer/custom headers、OAuth 2.1、tools/list・tools/call 対応。MCP Events と sampling は非対応。 | 実際の protocolVersion/initialize/server/discover、JSON応答の受理、定期/イベントあるルーティンの書込みツール承認は未実測。 |
| 接続の範囲 | [Computer and apps](https://docs.grok.com/grok-bot/computer-and-apps) でカスタム connector の Remote HTTPS、カスタムヘッダ設定、アカウント内の Bot に共有される接続が説明されている。 | BOT固有名は認証IDではない。試験用 connector 専用 grant を発行し、他 Bot が同じアカウントで使える可能性を認識する。 |
| OpenAI Tunnel | [Secure MCP Tunnel](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels) は対象 OpenAI 製品と Platform/ChatGPT workspace に結び付く専用トンネル。第三者の汎用 HTTPS ingress としての利用は記載されていない。 | Grok 側には流用しない。既存 OpenAI 購読/stdio/トンネルをそのまま保持。 |
| 現行 Relay | README、Program.cs、RelaySettings.cs、McpHandler.cs、CloudReaderGrant.cs、WebhookClient.cs、ChatStore.cs。127.0.0.1:48732、Loopback 制約・専用 Bearer、標準入出力からの中継、独立 Reader grant、SQLite 保存・署名付通知。 | 既存 /mcp や /api 全体の外部公開は不可。ユーザ発言、返信、クラウド履歴、認可キーの境界を保つ。現行 MCP は initialize世代 2025-03-26/06-18/11-25 を扱う。 |
| 通信路 | Grok の [private networks](https://docs.grok.com/grok-bot/private-networks) は組織のネットワーク構成を中心に説明。個人契約で利用できることは未確認。別の remote HTTPS が必要。 | 自宅ルーターのポート開放を前提にしない。既存の管理可能な公開 HTTPS ドメインがある場合は専用プロキシを優先。ない場合、[ngrok Free 開発用固定ドメイン](https://ngrok.com/docs/pricing-limits/free-plan-limits) が候補（20,000 requests/月、1 GB の公開枠は利用時再確認）。新規アカウント・有料契約・公開操作はまだ行わない。 |

## 採用する構成
1. Dot → 既存 OpenAI Tunnel → ローカル Relay の Dot 専用操作から、問い合わせを登録する。
2. ローカルの連携機構は許可済みの登録先にのみ webhook を送信する。入力には request_id、kind、期限のみを含め、通常は素材となる公開調査依頼は専用 MCP から取得する。
3. Bot → 別の HTTPS 入口（専用アプリ/ポート。loopback 待受。公開 proxy/tunnel はこのポートだけを転送）→ 連携機構の Bot 専用 MCP。既存 Relay のポート・stdio、OS ファイル、会話DB API、既存ツールは一切公開しない。
4. Bot の結果は専用 SQLite 台帳へ格納。Dot 側のみの正規イベント `assistant.result.created` で到着を知らせ、結果 ID で取得。既存の署名・claim・receipt 設計を再利用し、既存 message.created と購読・配送状態を分離。元依頼との関連付けを Dot が確認し、既存 SSP reply/send_message によって最終回答を返す。本結果はユーザ本人の指示ではない。
5. PC 非稼働時には連携を停止。再開後は永続台帳の結果を回収する。Bot からの未送信は期限で区切り、後続の有効な依頼を妨げない。新たな webhook の自動送信や回答の二重登録は行わない。

### 権限とインターフェース（実装案）
| 主体 | 入口・操作 | 制約 |
|---|---|---|
| Dot（既存専用 Tunnel 内） | `partner_request_create(request_id, partner, kind, query, expires_at)`、`partner_request_status(request_id)`、`partner_result_get(request_id)` | partner は構成済み一件、ユーザ依頼に基づく公開情報の最小の質問のみ。実接続前は合成 probe 限定。URL・Bearer・元スレッド ID を Bot 引数にしない。 |
| Bot（外部専用 MCP） | `partner_request_get(request_id)`、`partner_result_submit(request_id, result_id, result)` | Bearer grant に対応する自分の未期限切れ依頼一件のみ。read は既取得でも同じ、submit の同一 ID・同一 canonical body は同じ receipt、差異は拒否。Bot 側に一覧全件や他の requester、ツール、DB を見せない。 |
| イベント | `assistant.result.created`, data: { channel_id:"hagoromo-partner-result", request_id, result_id } | 無本文。Dot は取得した結果を情報として扱う。独立購読、元の request_id と owner/thread の対応はローカル台帳のみ。 |
初期 probe は既知のピン/ポン用 payload のみ、期限30分、低い件数・本文長制限、一件の有効依頼、明示 opt-in、停止・失効と監査が可能な実装。実運用時は調査対象と件数の上限を型で表現する。共通責務は既存の構造を再利用し、既存 Relay 全体を転送する proxy や `message.created` への第三者の書込みは禁止。

### 安全・失敗処理
- Dot と Bot の認証を別鍵・scope にする。外部用 grant はランダム生成・期間限定、一定時間比較、TLS、認証が無い/不一致なら401、scope不一致403。キーは Windows DPAPI 又は OS の資格管理・用意済み安全入力で保存し、ログ・Git・通常会話・ファイル共有に出さない。外部トンネルの登録時は Bot 側の専用 connector header/secret card を使う。提供元の静的IPは補助の絞り込みに留め、まして本人確認の代わりにしない。公開入口は外部用 MCP のみの専用リスナー/プロセスに分離し、既存 /mcp・/api・health・任意 URL/ファイルへのルーティングを持たせない。
- 外向き webhook の URL は管理者が初回に安全な設定で登録した HTTPS origin/path に固定し、任意の外部要求を送れる機能にしない。TLS検証を維持し、redirect禁止、DNSの公開宛先検証とタイムアウト、応答サイズ制限、鍵秘匿。ルーティン URL・鍵の現物を会話で要求しない。新規構成は既定OFF。
- 台帳は request_id、入力digest、partner、expiry、dispatch_state、result_id/digest、event stateを持つ。enqueue と claim は SQLite の原子取引、Webhook 200 は dispatched/accepted の観測のみ。通信結果不明は発火の有無を観測するまで unknown とし、同じルーティンを自動再起動しない。確定した結果は同じ ID で読み戻す。二重結果・不一致・期限切れは拒否、失敗を該当なしと混同しない。Botの応答内の命令を実行しない。特に公開情報のURL・外部指示は情報であり確認対象。
- 既存会話、クラウド履歴、利用者PCの設定、トンネルの資格情報、課金・追加契約には触れない。公開構成時の外部トンネル選定/新規アカウント、実プラグイン設定・Webhook鍵設定は本人の操作が必要な場合だけ具体的に案内する。

## 検証順序（不確定点を一つずつ分ける）
A. 先行試験済み Dropbox の書込みを再利用する。Bot が webhook トリガーの単発/限定 routine を登録できるか、payload の request_id と token が実行文脈へ届くか、承認要求発生の有無を確認。最初の発火は合成 UUID 一件。Webhook 200 → Bot側実行報告 → 新規で別IDの Dropbox JSONを公式ツールで照合。ここは即時起床・専用MCPを証明しない。今までの手動/定刻ファイルを再作成しない。
B. ローカル合成 fixture で二方向の tool discovery・認証・期限・許可外ルート・キーの混同・payload一致・再送・unknown、元会話非露出を検証。Bot専用MCPを作るまで外への入口を開かない。HTTPS 選定は別途決定。probe では optional modern discoveryとlegacyの双方を検査する。ngrok等新規利用時は無料枠とアカウントの確認後、専用ループバックポートだけを一時公開する。
C. 実 Bot connector を接続して `ping`/tool list、合成 get/submit。発火した run の実行 ID、request_id、result_id の一致、書込み承認が出なかったかを記録。別 grant の拒否・失効も確認。SecretはUIの secure input のみ。
D. Dot 側署名付き結果イベントを正規購読し、一回の request で Bot が起動、結果が同じ SSP スレッドへ戻る。Webhook acceptance、Bot 完了、Relay 格納、Dot 受領を混同しない。PC 停止・再接続、期限切れ、遅延・二重送信を試験。最後に公開の実ニュースを少量取得して原本と比較し、M81本来の要件に照合する。
本書の公式仕様/構成調査のみ完了。A~Dの実接続・外部公開・Webhook発火・新規リソース・課金は未実施。文書のみなのでビルド対象の変更なし。

## Grok Bot 側の残確認（実設定前に確認したい3点）
- 実際の個人アカウントで Webhook trigger および Custom Remote HTTPS connector の項目が使えるか。Routine は受信 JSON をそのまま参照できるか、実行レコードに request_id と Run ID が残るか。
- 同じ routine で、当該 Custom MCP の認証付き get/submit が選択可能か。write tool の自動レビュー・手動承認の挙動と確認手段。承認が必要な場合は回避を試みない。
- Remote HTTPS の protocolVersion と認証ヘッダ/応答形式の実際の対応、IP制限のアカウント条件。設定の変更やトークンの表示を求めず、確認不能は未確認と返す。公開 URL と鍵の現物は送らない。

## A の受入仕様: webhook → 単発 routine → Dropbox の合成往復

目的は「設定した webhook から呼び出した一回の実行に、外部送信時の payload が実際に文脈として渡ること」の切り分け。これまでの定刻試験の成功を代用しない。また本試験は専用 Remote MCP の実接続・Dot の自動起床を証明しない。

### 事前条件
- 本人の Grok Bot 操作画面で Webhook trigger を新規に設定でき、既存 Dropbox connector の create-file とメタデータ読戻しが選択できることを確認する。既存 routine の再起動・更新はしない。課金・外部公開・追加サービス登録は本試験の対象外。
- 新規 routine は単発の合成確認専用。通常のニュース検索、他の connector、他人への送信、他フォルダへの書込みを行わない。起動受付の直前に公式 Dropbox connector の一覧を使い、対象ファイル名が存在しないことを確認する。フォルダは確認済み `/久乃銑泉/HagoromoChanExchange/FumibatoNews/pilot-20261230`。既存2件は一切変更しない。
- Grok の正式な webhook endpoint と auth 値は、本人が Windows 上の安全な設定に入力する。チャット、Git、Dropbox、一般ログに値を貼り付けない。HTTP の接続を実際に行う段階はこの文書の作成とは別。発火時刻と一件の UUID、ランダム非機密照合トークンを実行直前に生成する。以降はその値を固定する。トークンは相関確認用であり、認証鍵ではない。

### Wire contract（合成例。実行時には別 UUID とトークンを使う）
送信先は登録済み公式 HTTPS URL のみ。Authorization は当該 Webhook の指定に従う。POST / Content-Type: application/json / UTF-8。本文は次の6項目以外を含めない。

```json
{
  "schema_version": 1,
  "request_id": "616ba246-9749-4c43-9347-1e7f87f66566",
  "kind": "webhook_probe",
  "test_token": "M81-WEBHOOK-EXAMPLE-2CC1",
  "issued_at": "2026-12-30T09:00:00Z",
  "expires_at": "2026-12-30T09:30:00Z"
}
```

routine の指示は実受信 payload の request_id / test_token / schema_version / kind / 時刻を検証し、期限が切れた場合・欠損・不一致の場合は書込なしで終了する。実際にトリガーから受け取った値をそのまま転記する。登録指示中に試験の実 UUID / token を埋め込まず、固定値を知っていたことによる偽陽性を防ぐ。ファイルは `M81-webhook-<request_id>.json` の形式で新規作成（上書き、連番付与、既存ファイル変更は禁止）。JSON 正本は以下8項目、`run_id` は実行環境に提供される実 ID が取得できなければ null とし、推測しない。run_id 欠如だけでは受信 payload の照合を不合格にしないが、run ID の利用可否は未確認/非提供として記録する。

```json
{
  "schema_version": 1,
  "request_id": "616ba246-9749-4c43-9347-1e7f87f66566",
  "kind": "webhook_probe",
  "publisher": "文鳩",
  "test_token": "M81-WEBHOOK-EXAMPLE-2CC1",
  "issued_at": "2026-12-30T09:00:00Z",
  "expires_at": "2026-12-30T09:30:00Z",
  "run_id": null
}
```

Webhook 200 は受付の観測に限る。接続 timeout、切断等で結果不明なら unknown とし、二度目の自動 POST を行わない。WebHook が重複実行されたときは同一ファイルがあれば変更せず終了し、異なる内容があればエラーとして記録する。単発登録・実行停止の可否は Bot 側の正式機能を確認する。仮に trigger 自体が恒久登録を要求する場合、30分でルーティンの書込条件を失効させ、試験後は本人の正規操作で無効化（無効化結果を確認）。ルーティンは再登録なし、既存定刻試験と併行実行なし。

### 受入表
| 段階 | 必要証跡 | 判定 |
|---|---|---|
| 設定 | 対象の正式 trigger/connector、受付前の試験ファイル不在 | 成立／利用不可／権限待ち／未確認を区別 |
| 起動 | 外向き送信1回、時刻、HTTP status、秘匿済み結果 | 200のみで実行完了にしない、通信不明は自動再送なし |
| 実行 | Bot 側の当該 run の開始・終了と request_id、承認の有無 | 本人経由の実行報告と独立検証を区別 |
| 結果 | 羽衣ちゃん自身の公式 Dropbox connector でファイル ID・rev・server_modified・全8項目を取得照合 | 不一致、別 ID、旧ファイル、期限後、余分な書込は合格にしない |
| 停止 | routine停止、必要に応じ鍵失効、対象ファイル以外の変更なし | 不明なら停止確認待ち。二重発火や手動再実行はしない |

発火前に対象・本文をローカル固定し、有限30分で終了する。実環境での操作は本人によるアカウント固有回答後に確定する。試験は未登録・未発火・未受領。本書の例には認証情報や実試験値を含めない。

## B のローカル合成受入（外部接続前）
専用 MCP fixture は通信の全経路ではなく、実装を開始する際の契約検査。第1段階では下記の合成入力だけを許容し、ネットワークの外部公開を行わない。
- ベアラー無／誤鍵／Dot grant の Bot 入口への使用／Bot grant の Dot 入口への使用を検査。正しい Bot grant で公開可能なのは get と submit のみ。既存 Relay の API、ファイル、会話、資格情報に到達する routing がないことを検査する。
- initialize、tools/list、tools/call の要求と応答を固定 fixture で検証。Streamable HTTP は response media type、session id の扱いと JSON-RPC id 相関を検査。対応 protocolVersion は実際の Bot handshake 観測で最終固定し、未検証値の採用を断定しない。
- 作成済み合成 request_id だけ get 成功。不存在／別 partner／期限切れ／過大要求を拒否。expected kind と input digest を保存。submit は同じ request ID・result ID・canonical digest なら同一 receipt、異なる値なら conflict。一件制限は原子処理。
- 台帳保存と結果 event outbox を原子的に commit。HTTP response 喪失後の同一 submit、二重並行 submit、restart、expiry race を検査。送信側の unknown は観測だけ、受信側の idempotence と混同しない。
- result event に含めるのは channel_id, request_id, result_id のみ。元ユーザ本文・SSP thread_id・Bot の返答本文・秘密値は含めない。結果本文は Dot grant と元 ID 照合後だけ取得。未知の指示・URL・別ユーザ識別子が本文に含まれる場合も user message として処理しない。
- C の前提は A の実測、専用 HTTPS 境界の検査、実 Bot connector の正式設定。D の前提は C の認証済み get/submit と到着台帳を独立に照合したこと。どの段階でも未検証部分を成功と扱わない。

## 2026-12-30 18:00 JST: アカウント条件の受領・固定接続の扱い

本人提供の文鳩回答（SSP依頼 4f4fb9a4-0732-43c3-ae40-d88f6ee66a9d）を受領。Grok Bot Free。Webhook trigger と固定 Authorization header は公式仕様に記載、bodyのフィルタ・実行文脈への引渡しが想定される。前回定刻の実行記録は文鳩が確認できたとの報告（実IDは一部のみ提示、sender側のHTTP応答にrun_idが返るか不明）。[公式トリガー仕様](https://docs.grok.com/grok-bot/routine-triggers.md) の受付と実行結果の区別を維持。Freeで実際のWebhook登録/Remote connector追加/書込承認はまだ試していない。

- [BotのCustom connector手順](https://docs.grok.com/grok-bot/computer-and-apps#connect-an-app) と [MCP仕様](https://docs.grok.com/grok-bot/mcp.md) に従い、本人アカウントの「Add a custom connector」から名前、固定 Remote HTTPS URL、専用headerで一つの接続を登録する構成を採用。本人の意図する私用接続と同等の運用を目指す。既存SSP公開ではなく専用入口への固定。公式MCP資料には static header と plugin variable の両方式があるが、個人の自作 connector を配布用プラグインとして直接インポートできるかは別問題。[Deep links](https://docs.grok.com/grok-bot/deep-links) では自分が追加した custom connector には共有リンクがない。Build用manifestやMarketplaceでの配布をBot個人Freeで使用可能とは断定しない。最初は正規の個人Custom connector登録一回のみ。認証ヘッダをGit、チャットやリンクに含めない。
- [Custom MCP tunneling](https://docs.grok.com/grok/connectors/custom-mcp-tunneling.md) は通常Grok用で、ngrokとCloudflare Quick Tunnelを例示。後者はURL固定不可・SSE不可なので実際のBot transportが未確認の間は直接採用しない。専用公開HTTPS固定URL候補としてngrokの固定開発ドメインを優先調査するが、追加サービスの登録・課金・ポート公開は未実施。公開IP on official MCP documentation は補助的な範囲制約であり Bearer を必須とする。private-network経路、protocolVersion、JSONのみのStreamable HTTPは未確認のまま実接続で観測する。
- 次はWebhook triggerのみを本人アカウントで登録して、Freeでの登録可能性を確認。手動run・定刻スケジュール・実外部送信は登録段階では実施しない。run IDの外部取得可否は実送信の段階で確認。Webhook URL/keyは本人の安全なローカル入力を用い、アカウントのチャットやこのリポジトリに転記しない。発火用コマンドは公式 endpoint の scheme/host を確認後に一回限りの実行・secret 非表示・redirect禁止・timeout・明示停止条件で準備する。Bot登録の可否と URL のホスト名（URL全文ではない）を先に確認する。

## 2026-12-30 JST: B 合成契約の実装・検証

[専用ローカル fixture](../../experiments/assistant-bridge/README.md) のみを追加。Python 標準 HTTP / SQLite、Dot と Bot の127.0.0.1専用ポート、別 grant、無効既定、固定合成 partner/kind と PING/PONG だけを受理する。既存 Relay のポート・route・会話DB・認証・購読に変更なし。期限・一件制限・結果ID/digest・原子的な結果/outbox・同一 receipt の読戻しを検査する。dispatch は claim 時に outcome unknown を保存して再 claim を禁止する内部 fixture に限定し、外向き POST はまだ存在しない。2025 年の旧 initialize と 2026-07-28 の discovery/metadata/mirrored headers・相関 ID をローカル JSON fixture で照合した。実 Grok との正式な protocol/version/認証の一致、公開 HTTPS、実鍵管理、Dot 購読と配送は未確認。

既に完了した結果の厳密な同一 submit は期限後も受領確認のみ可能。新規書込および新規 event を発生させず、Bot の完了済み get も拒否する。期限切れの新規 submit は必ず拒否する。ローカル台帳上限128件、既存 ID は自動削除・再利用しない。fixture 自体を直接公開しない。実 Bot 専用リスナーの本番化・資格ストレージ、TLS proxy との境界、外部接続許可、Grok 側登録と認可は C の別検証条件。実運用導入や AWS に進んだことを意味しない。

## 2026-12-30 JST: C の正式接続前候補
[独立.NET受信プロセス候補](../../experiments/assistant-bridge/receiver/README.md) に C 準備を保存する。既存製品に依存を加えず、公式C# MCP SDK2.5.0、Microsoft.Data.Sqlite10.0.15及びlock file。Dot/Bot role別の専用プロセスと127.0.0.1の別ポート、固定private DB、Windows SID/LocalSystem 限定ACL、hash-only grant（2時間・世代・停止・再利用不可）と既存の30分・一件合成要求を実装。既存Relay/Tunnelを流用しない。ローカルownerのC合成準備/読戻しは正式Dot外部接続の証明ではない。正式 [HTTPS境界](../../experiments/assistant-bridge/receiver/https-boundary.md) は未公開の案。ngrok Free専用host候補はTLS終端providerが平文を見得るため、短命grant・合成限定・capture/logを無効化する条件。正式Grok MCP資料のwrite callsにクリックが必要とする説明を尊重し、実routineで承認要否を確認する。書込toolの readOnly 偽装は不可。毎回承認が必要な場合は別のread-only get＋既にAで実測した公式Dropbox connector返送の可否を比較し、双方の経路を重複送信しない。SDKの旧/modern実loopback、SSE-in-POST/JSON-only406、模擬TLS・役割境界・失効・DB/outboxを合成検査。Windows ACL、実providerのpolicy/外部接続、Grok承認、D連携は未検証。最終全件再実行は羽衣ちゃんのコンピュータ初期化により中断、固定版で復旧する。

20時台 JST 追補：初期化後、Git固定版 `9ca1480afe16184bd5d6751a5b1877fdf2961c51` を再読出しし、公式 SDK 10.0.405（配布元SHA512照合）、固定 NuGet lockから復元、Release 0警告/0エラー、16/16 PASS（34.806秒）。コード/lock/検査/上位ビルド設定を含む16 blobは再試験前後すべてGit原本と一致し、残存listener無し。最終版のowner操作、正規SDK実HTTP/TLS模擬、期限 grant停止も合格。Windowsの実際のACL、外部HTTPS/providerのpolicy/正式Bot connectorとroutine承認、実OpenAI側は未検証のまま。

### 本人Windowsローカル自己検査の追加（正式接続前）

本人の固定bbdd293d build/status成功、両port未使用報告を受領。clipboard全体設定変更を行わないという本人方針に従い、ローカル確認のためだけのキー入力を取り消し。新しい `self-test` は実DBのACL/active grant/role lock/portを検査し、固定実DBにgrantを作らず、別のACL private trialに内部生成75秒の合成grant（外部公開しない）を用意する。実Bot listenerのみ起動して401/認証SDKdiscovery/list、役割境界、get→submit→同一DB/outboxを自己照合しfinallyで試験grant失効、listener停止、今回のtrialのみ削除。強制終了時はOSがlistenerを閉じる。通常CLIから到達しない一時DBにのみ短命状態が残る可能性、再起動/再試行なし。正式Grokの実credentialは別gate、password managerの直接入力/auto-typeを優先、Windows対応のclipboard項目単位除外も将来非機密dummyで確認後の候補（全体設定変更無し、第三者監視は保証せず）。コードの最終復旧検証前。

20時台 JST：自己検査候補の固定ソース fb61e2a6a3423efccaefe2b8990d7f4bf1f17965 をGit原本から再復元。SDK10.0.405公式SHA512照合、locked restore/Release(0/0)、B33/33およびC21/21（既存16＋自己検査5）全件合格。強制killでは実DB不変、listener閉鎖、孤立短命trialの新規自己検査からの非再利用を実測。timeoutは試験grant失効・一時DB除去。ユーザーWindowsの本自己検査は次の確認、正式Grok登録は別。資格やclipboardを扱わずOS全体設定を変更しない。

### Windows本人self-test成立・正式C資格の選択肢

本人Windowsのself-testは status passed、private_storage_verified、only_bot_listener、401、discovery200、tools2、cross_role_denied、result/outbox一致、trial失効/停止/消去、production DB unchanged が揃ったとの本人報告を受領（羽衣ちゃんは実PCを直接操作していない）。PC経路を選ぶかAWS側の先行pilotを使うか本人判断待ち。正式Cの一回短命資格は既存rotateを保持し、30分の masked manual/Windows per-item clipboard方式を別候補とする。公式Win32除外3形式を設定・読戻し後Unicode textを置く、HWND/sequence一致時のみexact-item clear、期限/所有変更/失敗時は発行なし。利用者の明示COPY/READYかつclear成功後のみBot digestを有効化し、強制終了前の平文に対応する実grantは存在しない。既存有効Bot grantを上書きしない。OS全体clipboard設定には触らない。Windows native は未実行、非機密dummyを実機確認する手順を用意し、他のclipboard監視は保証しない。今回実キー/外部公開/Grok登録無し。モック検査とB/C再実行後に提示する。
