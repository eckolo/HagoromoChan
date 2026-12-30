# 他アシスタント連携・合成契約 fixture

既存の SSP Relay や会話 DB、トンネルとは無関係のローカル検証用コード。製品への組込みや公開用サーバーではない。Python 標準ライブラリだけで、試験中に生成する別々の Bearer grant、別々の 127.0.0.1 の動的ポート、専用の一時 SQLite を使う。Bot と Dot の入口はそれぞれ `/mcp` の一つだけ。既定は無効。ポート転送を行うコード、外向き HTTP 呼出し、Grok・OpenAI・AWS・Dropbox の資格や API は含まない。

## 実行

Python 3.12（試験実績 3.12.16 / SQLite 3.55.0）。リポジトリ直下から:

```sh
cd experiments/assistant-bridge
python3 -B -m unittest -v test_partner_bridge
```

全テスト終了時に listener を shutdown/join し、各テストの一時 DB を片付ける。実データに対する起動手順、常駐設定、公開トンネルや鍵入力手順はまだ提供しない。Python の標準 HTTP サーバーは本 fixture のループバック試験用であり、公開するものではない。

## 入口と合成データ

| 入口 | 操作と役割 |
| --- | --- |
| Dot 専用 | `partner_request_create(request_id, partner, kind, query, expires_at)`, `partner_request_status(request_id)`, `partner_result_get(request_id)` |
| Bot 専用 | `partner_request_get(request_id)`, `partner_result_submit(request_id, result_id, result)` |

固定合成 partner は `fumibato-probe`、kind は `bridge_probe` のみ。query は `PING:` + 32 桁大文字十六進数、result は kind/input_digest/response（同トークンの `PONG:`）の3項目のみ。実ニュース、任意の文章・URL、会話 ID、秘密、任意ファイル操作、任意の外部接続は拒否する。要求 ID・結果 ID は小文字 UUID（非ゼロ）。入力の SHA-256 はキー整列、空白なしの JSON の ASCII bytes。結果の SHA-256 は同様に result 本文から算出。JSON 重複キー・非整数数値・過大/過深/過多の構造を拒否する。本文最大 8192 bytes、期限は UTC 秒単位の Z 表記、現在より先かつ最長30分、一度に未完了・未期限切れの一件だけ。完成済みの Bot get を許す必要がないため拒否する。

別の grant、誤鍵、無認証、失効は相互に独立して検査する。Bearer 検査は SHA-256 固定長・一定時間比較。DB 操作では役割と grant の期限をトランザクション内でも検査する。認証ありでも未公開 tool は拒否する。Host は実ローカルアドレスとポートに限定し、Origin は無しまたは同一オリジンを許容。他の path、リバースプロキシ機能、GET stream、session ID、SSE 専用 Accept は拒否する。

MCP wire は単発 JSON 応答の Streamable HTTP を合成クライアントで検査する。旧 initialize／initialized と 2025-03-26、2025-06-18、2025-11-25 に対する fixture の応答、および 2026-07-28 の stateless discovery / header・metadata・resultType・ID 相関を検査した。現時点では JSON 応答、ツール一覧・単発呼出しだけの部分実装であり、実 Grok サーバーとの互換性認証や全規格適合を意味しない。実クライアントのバージョン、ヘッダ、SSE 要否、正式認証の観測は C で行う。

参考: [2025-06-18 transport](https://modelcontextprotocol.io/specification/2025-06-18/basic/transports)、[2026-07-28 versioning](https://modelcontextprotocol.io/specification/2026-07-28/basic/versioning)、[2026-07-28 tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)。AWS 合成 pilot の認可・データモデルは別責務（JWT / DDB）であり、ここから利用しない。

## 永続状態 / 受領の境界

- create/read/submit の検査を SQLite `BEGIN IMMEDIATE` 内で行う。request/result ID・digest を永続化する。128 件の fixture 台帳上限に達したら停止し、過去 ID を自動削除・再使用しない。
- 仮の dispatch は内部関数 `claim_dispatch` が送信前に `unknown` を永続化した時点で一回だけ取得できる（外部 POST 自体は未実装）。中断・再起動しても再 claim しない。後日観測された HTTP 受付を `accepted` と記録しても結果完成とは別。内部操作は MCP に登録しない。
- response 喪失時は、同一 ID・同一 canonical body の create 状態照会または submit receipt 読戻しで照合する。既に保存された結果の厳密な同一 submit は期限後も受領確認を返せるが、新規書込・再発火・新規イベントはしない。別結果 ID/内容、別依頼の結果 ID 再使用、期限後の新規 submit は拒否。
- result と outbox は同一トランザクション。outbox は内部 fixture observer のみ。イベント名 `assistant.result.created`、data は `channel_id: hagoromo-partner-result`, request_id, result_id の3項目だけで、元本文やスレッド、結果本文、資格は含めない。外部の購読や配送・署名・再送、受領確認は未実装。
- 安全な停止は listener を閉じること。試験 grant はテストごとに生成してメモリに保持し、期限切れとローテーションを検査する。実運用の Windows DPAPI/資格管理、秘密 UI、管理ストレージの ACL、ログ/監査・運用の保持/削除方針は C の前提として別確認。

## 検証

羽衣ちゃんのコンピュータ上で実ループバック HTTP と一時物理 SQLite の 33 テスト合格。2つの入口と独立期待 tool 集合、過不足の負の対照、認証/認可/境界、wire、権限なし通知の副作用防止、期限競合（書込ロックを held）、並列 create/submit/claim、digest 不一致、結果/outbox 原子rollback、応答未受信後の同一 receipt、別 Python プロセスからの物理 DB 読戻し、claim 後の強制プロセス退出、期限による slot 解放を検証した。OS の実ユーザ端末、実 Grok 接続、公開 HTTPS/proxy、Dot の専用 Tunnel tool 連結・署名購読と同一 SSP スレッドへの配送、本番における長時間停止復帰は未検証。外部公開・利用契約・課金・新規資源なし。

次段階は本 fixture を直接公開することではない。C の正式接続に必要な専用プロセス/永続認証・公開 HTTPS 終端の設計、登録される Bot 専用 grant（アカウント内共有の可能性）、実クライアントからの list/get/submit を別に確定する。D の Dot 経路と結果イベントの実購読・通知も別段階。製品コードへの取り込みは実経路と運用安全性を確認してから判断する。
