# M81 AWS新聞受信の7日間合成pilot（2026-12-29 JST）

## 目的と境界

本人の19:16 JSTの「推奨案で、優先度に従って進める」に沿う。既存M81の都度SNS検索を維持し、PCに依存しない新聞原稿の受領・分析台帳を専用の架空feedで検証する。現main `b0a5c571b8ca10e14235f5cc425de303cef08dd7` の登録原本は都度検索、既存作業枝 `de9a5f77010e16fdf2c7286ecc4e2d1f40776fb1` は方式比較を保存済み。本候補は同じ枝の[独立実験](../../experiments/m81-aws-pilot/)で、main/M33/M108・既存SSP Relay/Tunnel・既存購読・SNS・アカウント・契約を変更しない。

- 7日、東京 ap-northeast-1、1 feed。事前固定する合成原稿8件（手動1＋毎日1×7、重要・既報・該当なし・取得不能・未確認・訂正）に受領digestを限定。許可リスト以外を取引前拒否、分析結果も6種の合成分類だけ。実ニュース・実URL取得・本人会話・個人情報・宛先・実操作指示を入れない。同一ID/内容だけを再送。
- HTTP API＋役割別Lambda2＋オンデマンドDynamoDB、各専用ログ。JWT issuer/audience/subject/scope一致、feed境界、絶対時刻、7日上限、128KiB body、受領100件/claim各5回の上限。認証付きPOSTだけが操作、認証付きGETはデータなし405。固定原稿・job・未送出event outbox・受領数は単一transaction。条件付きwrite、強整合receipt確認、CAS・絶対lease、同ID重複と内容違いを別判定。分析完了、outbox送達、SSP受領は独立。初期候補ではSQS/外部dispatch/端末配信/TTL/PITR/Scheduler/追加CMK/Secrets Managerを作成しない。
- [OpenAI MCP Events](https://developers.openai.com/plugins/build/mcp-events)はDot対応の公式方式が存在。**この候補は実購読・配送を未実装**。内部outboxと署名primitiveをローカル検証。明示の認証済み `list_pending_news` から回収するAPIを先に実証し、別の公式購読/起床断面を追加・受入する。MCP Events自身のpollではない。2xx＝起床や分析完了ではない。

## 料金と停止境界

2026-12-29 20:24 JSTの東京公式価格JSONを匿名取得、[価格表・仮定](../../experiments/m81-aws-pilot/pricing.json) と `estimate_cost.py` で再現。USD、無料枠/割引なし、税/為替/各契約別。保守的に100発行・100分析、通常2KiB/上限128KiB、再送・claim/commit/照合・回収を含む5000 API/Lambda回、128MiB ARM×1秒、DDB WRU60000/RRU100000、本体0.1GB月、ログ取り込み/保存0.05GB/0.05GB月、転送1GB。7日でも保存は1か月全量で計算。

| 項目 | 東京単価 | 概算USD |
|---|---:|---:|
| HTTP API | 1.29/百万回 | 0.00645 |
| Lambda request | 0.20/百万回 | 0.00100 |
| Lambda ARM compute 625 GB秒 | 0.0000133334/GB秒 | 0.00833 |
| DDB 書込・読取 | 0.715/百万WRU、0.1425/百万RRU | 0.05715 |
| DDB保存 | 0.285/GB月 | 0.02850 |
| CloudWatch取込・保存 | 0.76/GB、0.033/GB月 | 0.03965 |
| Internet転送 | 0.114/GB | 0.11400 |
| 基盤合計 | 無料枠除外 | 0.25508（約0.26） |
| 任意標準アラーム1 metric月 | +0.10 | 約0.36 |

x86ならcompute0.01042、合計0.25717。任意の毎分Scheduler×7日10080回はschedule0.0126＋Lambda0.0230＋4KiB/runログ等を含め約0.07追加（初回は作らない）。S3 stagingの実固定ZIP18,544,234 byteを0.02GB月・PUT/LIST10回・GET/その他20回に丸め、東京S3 Standard 0.025/GB月・PUT0.0047/千・GET0.0037/万（公開JSON版2026-12-14、20:40 JST頃再確認）で約0.000554ドル追加。基盤とステージング合計ARM約0.255638、x86約0.257721ドル、任意alarm込み約0.36ドル。コード版変更時はZIP容量とexact VersionIdを再照合。OAuth IdP・Grok/ChatGPT・税/為替は別。価格は[AWS API Gateway](https://aws.amazon.com/api-gateway/pricing/)・[Lambda](https://aws.amazon.com/lambda/pricing/)・[DynamoDB](https://aws.amazon.com/dynamodb/pricing/)・[CloudWatch](https://aws.amazon.com/cloudwatch/pricing/)と地域別JSON。HTTP API128KiBは512KB刻み未満。DDB transaction単位2倍、強整合read4KiB刻み。最大サイズを全5000回読む/攻撃/大量再試行などは想定外。

提案：基盤のみ2ドルの運用目安（余裕を持たせる場合5ドル）、0.50ドル程度の低い費用警告を本人が容認するか確認。**金額上限の保証ではない**。[AWS Budgets](https://docs.aws.amazon.com/cost-management/latest/userguide/budgets-managing-costs.html)は請求反映遅延で超過、[HTTP throttle](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-throttling.html)はbest effort、Lambda予約同時実行0はcompute停止だけでAPI課金は別。allowlist・件数制限は受領量を抑えるだけ。厳密な金額上限が必要ならクラウドを起動せずローカル試験に留める。

停止は発行routine・Dot専用購読/poll停止、専用資格失効、IngressEnabled=NOでAPI/stage/routes/invoke許可の**実削除**確認、必要ならLambda新規compute停止。期限で全操作拒否。不明receiptは期限前に正本照合。合意した保持終了（推奨：試行終了時、必要でも合意済み24h以内）に専用DDB/専用LogGroup/Lambda/IAM/stack・別S3 exact versionを消去、資源一覧で確認し請求反映後再確認。PITRやbackupは初期無効（有効中のDDB削除で最大35日システムbackup保持可能性）。[TTL](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/TTL.html)は物理削除まで数日遅延し得るため、期限と実削除は区別。ログ本文/秘密は記録しない、Lambdaログ7日、Gatewayアクセスログ初期OFF（共有CloudWatch resource policy副作用を避ける）。他用途の接続・鍵・資源を保持。

## 実接続の前提

[Grok Bot FAQ](https://docs.grok.com/grok-bot/faq)：通常Grok/SuperGrokとGrok Bot/Buildの利用方式を混同しない。[クラウドroutine](https://docs.grok.com/grok-bot/skills-routines-and-automations)はPC閉時も実行、[Remote MCP](https://docs.grok.com/grok-bot/mcp)はStreamable HTTPとOAuth2.1/PKCE/refresh等を公式に案内する。無人MCP **書込み** が実行承認なしで完走する保証は未確認。[Grokの承認](https://docs.grok.com/grok-bot/approvals-security-and-privacy)の公式カードが出る場合は専用publicationのみ、全承認OFF不要。routine使用量・本人契約/残枠/自動補充未確認。合成試験はX APIなし。実SNSのX API creditsは後段の別費用。[Grokのapp接続](https://docs.grok.com/grok-bot/computer-and-apps)。

OpenAIの[custom MCP接続](https://developers.openai.com/plugins/deploy/connect-chatgpt)・[auth](https://developers.openai.com/plugins/build/auth)に従いOAuth2.1/PKCE、認可発見、認証済みissuer/aud/resource/subject/scopeのrole別到達性を確認。固定BearerはJWT authorizerのJWTとみなせない。IdPが未用意なら新契約/費用/設定を無断選択しない。現在実装したのは旧[MCP 2025-11-25](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)のJSON HTTPのみ。[2026-07-28新世代](https://modelcontextprotocol.io/specification/2026-07-28/changelog)・OAuth discovery/実JWT署名/実Grok/Dotクライアント疎通は未実証。必要な追加仕様を確定できなければ実発行を止める。

公式イベント新設は `events/list/subscribe/unsubscribe`、短期登録・signed challenge、HTTPS・全DNS IP検証/接続IP固定TLS/redirect禁止、購読×generation×原稿の安定event ID・exact生body・毎試行署名時刻・410/413再送停止、期限/解除。別途登録経路を実装し、公式接続で確認してから初めてdispatchする。現在の正本には内部outboxを保持するだけ、Standard Webhooks署名primitiveのローカル検証は実購読/実送信ではない。

## 反証可能な7日実施順

| 段階 | 操作・証跡 | 通過基準／停止 |
|---|---|---|
| 0 事前 | 本人条件（下欄）確定・開始UTC・専用feed・`make_fixture.py`で手動＋7号の固定UUID/digestとexpected_result生成。固定SDK localZIP、S3料金・削除、専用stack名確認。 | 条件未定/厳密上限必要/IdP不足なら作成しない。 |
| 1 構築 | 専用stackだけ。IngressEnabled=NO初期、認可を確定して入口有効化。料金警告、実JWT試験。 | 無認証/別role/別aud/sub/scope/未承認digest拒否、公式両者に適合。 |
| 2 手動 | 本人承認済み公式接続で手動合成1号、Grok history時刻/ID、AWS正本receipt・digest・outbox照合。同一ID/本文再送。 | receipt1件、内容違い拒否。HTTP2xxだけは不合格。 |
| 3 日次 | PC停止時を含む7日、Grok routine毎日1件、固定本文だけ。 | 最初のscheduled runに承認停止/期限内receipt無しなら無人発行未成立。同ID同本文以外を再発行しない。 |
| 4 分析 | Dot認証済み明示回収、claim、commit、試験分類をexpected_resultと照合。一般会話・SSP通知無し。 | 一意の分析記録、旧lease/競合拒否、元原稿あり。初期段階の合格は永続受領＋明示回収まで。 |
| 5 起床 | 上記別adapter実装・有効化承認後、公式購読・event ID/2xx/実Dot起床/commitを対応付け。一件の controlled delivery failure を回収。 | 実購読・実起床・分析commit全て揃って合格、未提供なら保留。fallbackは専用明示定期読取。 |
| 6 終了 | 7日以内に予定・購読・資格・入口停止、物理消去・請求遅延後の別確認。 | 未完了を成功扱いせず本人の他用途を変更しない。 |

### 本人が決めること
1. 使用AWSアカウントと費用条件（上記7日、基盤2ドル目安・5ドル余裕、0.50ドル警告、金額硬上限でない）。厳密上限ならローカルのみ。
2. 合成台帳/ログ/専用S3成果物の物理保持終了（推奨試行終了、必要なら合意済み24h以内）。
3. 既存OAuth IdPを使えるか、Grok Bot/Buildの利用枠・公式routine/custom MCP、Dotの公式認可を提供できるか。本人の具体アクションは利用アカウント選択、必要な公式接続/承認だけ。鍵/契約や実購読を推測で作らない。

候補検証は[実験README](../../experiments/m81-aws-pilot/README.md)に記録。
