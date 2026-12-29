# M81 合成新聞 pilot：公式 MCP Events の任意拡張（未デプロイ）

2026-12-29 JST。初期受領候補1068dbfの正本・作業台帳を維持。実AWS/外部callback/購読/課金なし。実ユーザーの接続情報も読み込まない。

## 公式仕様との対応

- [OpenAI MCP Events](https://developers.openai.com/plugins/build/mcp-events)：Dot対応、`events/list`, `events/subscribe`, `events/unsubscribe`。対応名は `news.issue.created`、固定feedの webhook のみ。subscribe受付は `id`, `refreshBefore`, `cursor:null`, `truncated:false`。no-replay、非null cursor拒否。署名済み一意challengeを2xxで正確にechoするまで登録しない。失敗は製品文書の -32015、理由 timeout/challenge_failed（ドラフト版の番号と混同しない）。
- [MCP 2026-07-28 transport](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http) / [server/discover](https://modelcontextprotocol.io/specification/2026-07-28/server/discover)：modern stateless dispatch、各要求の `_meta`/protocolとHTTPヘッダ一致を検査。既存initialize世代は維持。未対応世代を成功扱いしない。
- [OpenAI OAuth](https://developers.openai.com/plugins/build/auth) / [MCP authorization](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization)：実IdPのissuer/audience/resource metadata、PKCE S256、client registration方式、正規callbackホストは未確定。現在はAPI Gateway JWT authorizerで署名検証される前提の認可済みclaims fixtureまで。OAuth discovery/正規IdPの埋込・早期失効通知/照会は未実装。IdPのearly revokeが不可の場合は有効JWT/最大30分のgrantでの運用可否の確認が必要。実利用開始前に正規OAuth discovery・接続・権限と取消境界を確認する。正式callbackドメインを仮定しない。

## 実装境界

別DDB一feed、同時有効subscription一件。principalはissuer/aud/sub/scopeのhash、callback URL＋principal＋event＋固定argsに対して安定ID。JWT exp/試行絶対終了/最大30分/短い要求ttlの最小、挑戦予約10秒間隔・512回上限。URL・secretをKMSアプリ暗号化し、保存時平文を置かない。暗号化contextはfeed/subscription/generation:key-version/actor。analyst encryptのみ、private worker decryptのみ。鍵更新時には新鍵でchallengeし、同一世代/正本fence維持、最大120秒で旧新署名（旧期限まで）、以降新鍵だけ。解約で暗号文除去、世代/版のtombstone維持。

原稿受領と同じ取引でaccepted counterとedition_seqをCAS確定。新購読のfenceは正本counterを別表transactionで照合する。レースで失敗した登録は再試行まで購読成立にしない。登録以前やseqなしの旧outboxは再送対象外。通知は `{eventId,name,timestamp,data:{feed_id,edition_id},cursor:null}` の固定bytes、同じID／body・新しい署名時刻。1 tick 1件、lease・claim version、3試行上限。HTTP 2xxは送達受付のみで分析完了にはしない。408/429/5xx/通信途絶は制限内retry、410/413・redirectは停止。解約競合中の既送信は取り消せないため stale_unknown。時刻または世代が失効した後の新規送信はしない。既存list/claim/commitに正本がありイベント障害時にも回収は別経路。実サービス送達保証ではない。

HTTPS exact許可ホスト1件、443、opaque path/query保持、認証情報/fragment/IP直指定禁止、全DNS回答の公開IP性を検査してから数値IPへ接続、原ホストのTLS/SNI/証明書照合、proxy/redirectなし、payloadとchallenge response上限、絶対期限チェック。local TLS検査は固定の合成ドメインとloopbackへの注入dialのみ（公開IPには接続しない）。

## 任意の追加資源と費用（初期候補の$0.26外）

EventsEnabled=NOかつEventScheduleEnabled=NOが既定。明示承認なしには別表/CMK/workerを作らない。Events/ingress/schedule全YES・時刻gateでのみrate1m scheduler、worker最大1件/tick。東京、7日・10080 ticks、128MiB、worker平均1–10秒、1000 KMS操作、原稿最大100、転送/ログを少量に限定：追加概算 $0.35–0.50（CMK 7日約$0.23、DDB約$0.0143、KMS操作$0.003、Scheduler約$0.0126、API約$0.0016、ログ約$0.0397、egress約$0.0228、Lambda残差）。初期基盤込み約$0.60–0.75、保守的に鍵1か月全額を計上なら約$1.37–1.52。税・為替・IdP・Grok・任意alarm約$0.10別。硬上限ではない。

[東京Lambda/Scheduler/DDB料金](https://aws.amazon.com/lambda/pricing/) / [Scheduler料金](https://aws.amazon.com/eventbridge/pricing/) / [DDB料金](https://aws.amazon.com/dynamodb/pricing/on-demand/) / [KMS料金](https://aws.amazon.com/kms/pricing/) / [KMS削除](https://docs.aws.amazon.com/kms/latest/developerguide/deleting-keys.html) / [ScheduleKeyDeletion](https://docs.aws.amazon.com/kms/latest/APIReference/API_ScheduleKeyDeletion.html)。CMK $1/key-month日割、API $0.03/1万。pending deletion中鍵費用なし、cancel時遡及、disableのみでは請求継続。7–30日削除待ち（最大24時間延び得る）後のDeletionDate/NotFound確認。まずschedule・ingress・購読を停止、ログ/台帳/暗号文/保存物の物理消去を別に確認し、CMK削除待ちと課金確認を継続。KMSでなくDDB SSEのみはGet権限者から平文を隠せない。Secrets Managerは$0.40/月＋操作料/別状態整合、SSM SecureStringも既定鍵の権限とトランザクション境界の検討が必要。小さく分離したアプリ暗号化が今回の推奨であり別費用承認前には有効化しない。

初回実試行の本人決定は従来のAWS/Grokアカウント利用・上限目安・保持/削除時期・認証接続に加え、Events追加の費用承認。実MCP登録でcallbackホスト、OAuth metadata、grant/revokeの挙動を確認した後にのみイベント側を開く。既存HagoromoChan購読・SSPルートを変更しない。
