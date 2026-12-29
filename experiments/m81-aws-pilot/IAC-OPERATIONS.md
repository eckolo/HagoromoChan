# M81 AWS受領pilot：未デプロイIaC・実行条件と停止

**アカウント照会、S3アップロード、AWS検証API、契約、課金、リソース作成、外部接続は未実施。** 実AWS・IdP・Grok定期実行・DotのMCP登録／送信／起床は未確認。現行SSP、共有テーブル、トンネル、プラグインを変更しない。

## 構成・安全境界

- 東京 ap-northeast-1、専用 m81-synthetic[-…] feed、最大7日（handler/ledgerで期限検査）。成功新規号数100はledger上限で、試行はさらに固定fixture SHA256の1～16個のallowlistに限定。AllowedEditionDigestsは必須（小文字hex64桁、カンマ区切り、最大1040文字、既定なし）。実際の合成原稿だけを事前に生成・digest固定する。markerだけの自由本文入力を許さない。両Lambda環境で同一合成範囲を固定する。分析結果も専用の試験分類のみ。
- 純CloudFormation template.json。PilotApproved=YESのRuleがない状態では拒否（既定NO）。東京以外は全資源をConditionで無効にするので空stackを成功扱いしない。IngressEnabled既定NO、YES後に初めて専用入口を作る。パラメータは本人の個別承認を代行しない。
- HTTP API v2 stage pilot、JWTが必要な POST /mcp/publisher、POST /mcp/analyst および各認証済みGET（405拒否のみ。データ取得なし）。匿名入口、$default、CORS許可、Lambda URL、IdP、SSP/端末配送は存在しない。callback/scheduleは既定OFFの追加候補のみ。正式クライアントでGET/DELETE、protocol、OAuth Protected Resource metadataや登録可否を確認する。追加公開metadata等が必要なら別gate。
- 別authorizer/role/Lambda。JWT署名はAPI Gateway、固定role・issuer・単一audience・subject・scopeはhandlerでも照合。audience/subject/scopeの値はdistinct（Rule）。同じユーザーの通常のOAuth登録だけでは異なるsubjectを取得できる保証はない。IdPにて別の専用主体を発行できなければ実行を見送る。静的BearerをJWT扱いしない。実token・秘密値をparameters/source/log/会話へ入れない。別IAM principalに直接Invoke権限がないことを実アカウント承認後に確認（直接Invokeで偽造eventがJWT検証を迂回しないように）。
- 既定の専用DDB Standard/PAY_PER_REQUEST 1 table pk/sk。既定AWS所有鍵SSE。index/stream/TTL/PITR/CMK/secret管理なし（optional Eventsは別専用table/CMKのみ）。実roleは当該table ARN・LeadingKeys完全一致FEED#PilotFeed・Null拒否。publisher Get/Put/Update/ConditionCheck（transactionの原稿・quota・outbox・訂正元）、analyst Get/Query/Update/Put（claim/commit）。Scan/Delete/全tableなし。transactionはitem単位のIAM権限。sort-keyの用途分離はhandler/ledgerの責務で、本物個人情報や汎用SSPへ転用しない。
- arm64 Python3.12 128MB timeout10秒、reserved concurrency各1、専用Lambdaログgroup2つ7日保持。ログにはmetadataのみ、本文/token/subjectなし。API access log/詳細metricsはOFF。サービスによる既存CloudWatch resource policy自動作成・変更を避け、標準metricsと合成クライアントHTTP結果・正本レシートを証拠にする。Access logが必要なら専用groupと共有policy影響確認を別gate。
- stageのrate1 req/s burst2は各routeのbest effort soft throttle。API料金・拒否・重複・GET・再試行・ログ費用全体の硬上限ではない。reserved concurrencyはLambdaだけ、Billing/Budgetsは遅延する警告。厳密金額上限を要求され、アカウント側で強制遮断を証明できなければ実AWSは起動しない。
- callback・イベント送達・Dot起床・分析・SSP着弾は未検証。既定OFFでは受領原稿/作業/outboxのみ保存。Eventsを有効化してもoutbox pendingやHTTP 2xxをDot処理成功としない。認可済み list/claim/commitで回収する構成も別確認。

## オフライン検査とLambda artifact

```sh
python -B -m unittest -v test_template.py
cfn-lint -t template.json -r ap-northeast-1
python -B package_candidate.py --dependencies /explicit/pinned-pip-target --output-dir /dedicated/local/output
```

最初の2つは独立構造・負対照検査、CFN schemaのオフラインlint（AWS ValidateTemplate APIとは別）。3番目はevent_store.py/events.py/ledger.py/receiver.py/safe_webhook.py/signing.pyとrequirements.txt固定SDKの7 distribution（boto3 1.45.9、botocore 1.45.9、jmespath 1.1.0、python-dateutil 4.0.0、s3transfer 0.19.5、tzdata 2026.6、urllib3 2.8.1）のpure-Python wheel/RECORD metadata・SHA256・サイズを照合し、必要ファイルだけを固定順・固定時刻ZIP化。Lambda runtime提供SDKの版は使わず同梱を優先する。余計なdistribution/file・symlink・native code・改変・既存artifact衝突を拒否。entrypoint script/bytecode/試験データ/資格情報は含めない。要求するpip targetはrequirements.txtのexact pinでローカルに用意する（アカウント照会なし）。出力SHA256・提案S3 key m81-pilot/<sha256>.zip はローカルのみ。S3 uploadなし。実AWS arm64 runtimeの起動確認は別gate。

## 起動条件と終了

1. 本人が使用アカウント（他用途との分離）、試験開始終了時刻、AWS/Grok別費用と保存期限/消去を選ぶ。厳格な硬上限が必要なら強制遮断可否を確認。合意前にCreate/Upload/Connectしない。
2. 正式IdPの別publisher/analyst access tokenとissuer/audience/scope/subjectを確定、公式接続・権限カードは具体操作を本人へ示す。Grok無人発行やDot eventを保証しない。承認済みfixtureのcanonical SHA256を固定し、allowlistに列挙、元原稿と一致確認。異なる本文は保存拒否。
3. ローカル固定版ZIPのSHA256・内容照合後、東京同アカウントの明示承認済み専用versioned S3 artifact領域と正確なbucket/key/VersionIdを確定。bucket／versioning／uploadは別承認、料金と保持削除対象。既存共有bucketの設定変更はしない。templateはbucketを作らずuploadしない。新設が必要なら専用領域だけ選ぶ。
4. 別承認後のCFN変更セットはまずPilotApproved=YES、IngressEnabled=NO、EventsEnabled=NO、EventScheduleEnabled=NO、専用feed、UTC整数epoch start/end（<=7日）、digest list、両claim値、artifact3値を指定。実行前にstack名・東京・対象・権限・料金を確認。初期資源はtable1、logs2、roles2、functions2の7個のみ。APIは未作成。AWSアカウント/供給providerを推測しない。承認を値だけで代用しない。
5. 限定的な試験・実IdP契約確認後にIngressEnabled=YES（EventsEnabled=NO、EventScheduleEnabled=NOを維持）の変更セットを再レビュー。専用HTTP API、stage、authorizer2、integration2、認証route4、route限定invoke permission4（14追加資源）のみ。URLはstack output。実HTTPS JWT/role/expiry/fixture/冪等性/GET405、AWS保存・Grok定期実行・Dot分析を独立に検証（SSP到達は今回の合成pilot対象外、別断面）。一般発言・本物SNS・無関係会話は対象外。
6. 終了/失敗では専用Grok routine、Dot poll/event taskを停止/解除し、専用認可失効。API ID・function/table/log group名・artifact bucket/key/versionを控え、IngressEnabled=NO変更セットで専用API/route/authorizer/invoke等だけ除去、UPDATE_COMPLETE・API ID物理消滅・旧URLが処理しない・Lambda/DDB処理停止を照合。401/403や時刻期限だけで料金停止と誤認しない。緊急時は承認対象専用Lambdaのみconcurrency0可能（API停止と別、後続stack更新の復旧も検査）。
7. table/logは合意済み証拠保持期限までは残す（PilotApproved=NOに戻して不要削除を起こさない）。合意期限後、専用stackのみ削除。Delete/UpdateReplacePolicy Delete（合成専用）を選択しDELETE_COMPLETE＋table、roles、Lambda、log groupの実消滅を照会。TTLの日数遅延やログ保持7日をtable物理消去と同一視しない。stack外artifact exact object VersionId等は別に消去・残存照合。共用S3や既存SSPは削除しない。外部IdP/Grokの契約・routine・鍵は別確認。
8. 請求遅延があるため終了時と反映後の費用・残資源を別々に確認。実費/currency/free tier条件は料金別記録。支出超過の絶対防止は未証明。

## Optional Events追加候補（既定無効、一切未デプロイ）

- `EventsEnabled` は初期NO。PilotApproved=YESかつ東京の既存条件に追加した独立gate。YESでは公式callbackの実ホスト・OAuth/IdP・購読資格・料金/保持・外部通信の別承認後に専用EventTable・CMKを作成し、analystの追加policy/envを有効とする。EventCallbackHostは既定の空値が「未設定」の意味で、YES時Ruleで拒否。単一canonical lowercase DNS名のみ（scheme/port/path/query、IP literal、localhost、wildcard、末尾dotを拒否）。正式なホストを検証できない場合は空のままNOとし、推測や広いドメインを登録しない。
- EventTableは同一feedだけのdedicated pk/sk、AWS所有鍵SSE既定、stream/TTL/PITR/追加indexなし。CMKはcallback署名secretの封筒暗号専用であり、DynamoDB SSEのCMK化ではない。analyst runtime roleはEventTable Get/Put（version CAS/verification/revoke）、NewsTable sequence fence用ConditionCheckItem（既存Get/Query等はそのまま）、当該CMK Encryptのみ。workerはEventTable Get/Put/ConditionCheck（delivery CAS＋active subscription guard）、従来のNewsTableはGet/Query読み取りのみ、当該CMK Decryptのみ。両roleはいずれもexact table ARN/LeadingKeys FEED#feed/Null拒否、CMKはexact ARN・EncryptionContextの m81_feed一致、m81_subscription/m81_generation/m81_actor必須、指定4キーのみに限定。Key policyはAWS標準のaccount IAM委譲（管理・回復用のaccount principal、Resource *はこのkeyに付くresource policy内だけ）。runtime roleに管理・grant・反対向きのEncrypt/Decrypt・DeleteItemは付与しない。ただしアカウント管理者による権限変更は可能で、実環境の上位IAMも別途確認する。
- publisherのrole/env/認可入口にイベント権限は追加しない。analystのみPILOT_EVENTS_ENABLED=YES/NO、NO時のEVENT_TABLE_NAME/EVENT_KEY_ARN/EVENT_CALLBACK_HOSTはNoValueで省略し、旧受領pilotに戻す。workerはanalystのJWT issuer/audience/subject/scope構成値からactor authorityを照合し、access token/秘密値を保存・ログ記録しない。
- EventsEnabled=YESかつIngressEnabled=YESでのみイベントworker（events.dispatch_handler、arm64 128MB/10秒、予約同時実行1、専用7日log group・専用role・async invoke config retry0/age60秒）を作る。公開route/Function URLなし、既存の通知送信路やSSPは対象外。
- scheduleは別gate EventScheduleEnabled=NO既定。YES時はEventsEnabled=YES/IngressEnabled=YESが必要、EventScheduleStartUtc/EndUtcはUTC ISO秒で1970-01-01T00:00:00Zの無効化専用sentinelを拒否する。承認済みPilotStartEpoch/PilotEndEpochと開始終了時刻を正確に照合し、最大7日、開始＜終了を変更セット前に別確認（CFN Rule単独では日時の大小/epochとの等値を計算しない）。ScheduleGroup1、実行role1、rate(1 minute) schedule1のみ。trustはSourceAccount+専用ScheduleGroup exact ARN、policyはworker Function ARNのInvokeだけ。flexible time window OFF、最大retry0/age60、Lambda async retry0。台帳の回復処理は次の正規scheduleで行う。手動起床も専用workerの承認済み運用のみ。未検証callbackに接続したりscheduleをONにしない。
- 既定OFFは従来の21資源（入口ON時）と同じ範囲。EventsEnabledのみYESで入口OFFならEventTable/CMKの2資源追加、入口ONでworker関連4追加（API含む27資源）、独立schedule ONで3追加（最大30）。外部provider登録/実送信なし、作成/import/契約/料金発生なし。物理起床・配送・authorization・KMS IAM・外部DNS/TLS/socket動作は合成候補を保存しただけで、実AWS/実host検証による受入が必要。
- 費用は既存試算に加算。東京のCMK保管は月約USD1/本（実日割り・権限請求条件要確認）、Encrypt/Decrypt対称操作の目安USD0.03/1万回、Scheduler目安USD1.25/100万invocation（7日毎分10,080回≒USD0.0126、無料枠無視）、専用EventTable read/write/storage、worker Lambda実行、log、インターネット送信を別計上。料金公開表は[公式KMS](https://aws.amazon.com/kms/pricing/)／[公式EventBridge](https://aws.amazon.com/eventbridge/pricing/)を参照し、実アカウント条件・更新日・受入時の実件数確認が必要。配信回数/予約同時実行/予算警告は支出硬上限ではない。
- 追加の終了手順：まずイベントschedule flagをNOにする変更セット（専用schedule/group/role3のみ削除）と実停止、購読解除・認可失効、callback absenceを確認。次にIngressEnabled=NOで既存専用APIとイベントworker関連4を物理削除（イベントtable/keyはEventsEnabled=YESのまま証拠保持）。この時点でEventKey/ledger/logの残費用はあり得る。合意済み保持終了後のみEventsEnabledをNOにするか専用stackを削除し、専用EventTableの物理削除・CMK ARNのPendingDeletion状態・7日の削除予定日、予定日経過後に鍵消滅を確認。CMKの即時削除や料金停止は主張しない（AWS仕様の7～30日待機、今回7日）。削除直前に保持対象のciphertext等が残っていないことと本人の承認範囲を確認。共用鍵/テーブル/IdP/既存購読は変更しない。S3 exact artifact versionは別途削除、請求・残資源は反映後に再確認。

追加一次資料：[Scheduler service trust SourceArn=専用ScheduleGroup](https://docs.aws.amazon.com/scheduler/latest/UserGuide/cross-service-confused-deputy-prevention.html)／[Scheduler retry](https://docs.aws.amazon.com/AWSCloudFormation/latest/TemplateReference/aws-properties-scheduler-schedule-retrypolicy.html)／[KMS default account policy](https://docs.aws.amazon.com/kms/latest/developerguide/key-policy-default.html)／[KMS EncryptionContext条件](https://docs.aws.amazon.com/kms/latest/developerguide/conditions-kms.html)／[KMS削除待機](https://docs.aws.amazon.com/kms/latest/developerguide/deleting-keys.html)。

## AWS公式一次資料

[JWT authorizer](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-jwt-authorizer.html)／[Lambda integration 2.0](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-develop-integrations-lambda.html)／[CFN stage](https://docs.aws.amazon.com/AWSCloudFormation/latest/TemplateReference/aws-resource-apigatewayv2-stage.html)／[IAM LeadingKeysとNull](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/specifying-conditions.html)／[transaction item権限](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis-iam.html)／[CFN Rules](https://docs.aws.amazon.com/AWSCloudFormation/latest/TemplateReference/intrinsic-function-reference-rules.html)／[DeletionPolicy](https://docs.aws.amazon.com/AWSCloudFormation/latest/TemplateReference/aws-attribute-deletionpolicy.html)／[CloudWatch resource policy変更](https://docs.aws.amazon.com/AmazonCloudWatch/latest/logs/AWS-logs-infrastructure-CWL.html)／[HTTP API throttle](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-throttling.html)／[Lambda concurrency](https://docs.aws.amazon.com/lambda/latest/dg/configuration-concurrency.html)／[Budgets](https://docs.aws.amazon.com/cost-management/latest/userguide/budgets-managing-costs.html)／[TTL](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/TTL.html)。公式資料確認2026-12-29。
