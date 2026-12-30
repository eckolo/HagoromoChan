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
