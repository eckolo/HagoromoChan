# M81 第1フェーズ：AWS専用合成往復の初回運用計画

**現状はオフライン候補のみ。** この文書は本人による個別条件確定後の操作手順で、実AWSアカウントの作成・設定、外部送信、鍵発行、課金の許可を意味しない。一方向新聞配信はDropboxで成立済みなので一切含めない。主計画 [m81-aws-phase1.md](../../docs/design/m81-aws-phase1.md)。元AWS資産 1068dbf98ad86e05ded529a203604bc354f899c9 / f8d58e1783b4c303fa49154dc89af149664a4b1d を参照しつつ、別stack、別表、別role、別APIとする。

## 0. 本人が最初に行うこと（AWS資源作成とは別）

- 本人から管理者ログイン可、2FA可、東京利用可の報告を受領。現ログインがroot/IAM/assumed-roleのどれかは別途、CloudShellの読取りのみで分類し、共有するのは分類だけとする。既存の管理用IAM/assumed-role（MFA/権限確認済み）があればそれを維持し、ユーザー追加を強制しない。rootであった場合に限り、本人が公式AWS ConsoleでMFAと回復手段を確認し、可能ならIAM Identity Centerの短期資格による管理者を準備する。未使用単独アカウントでそれが未成立なら、本人がMFA付きコンソールアクセスの管理用IAMユーザーを一時的に設定する案もあるが、長期アクセスキーを発行しない。rootを通常運用に使わない。
- 本人が管理者に切り替え、AWS Consoleの東京リージョンを選択しCloudShellで操作する。CloudShellはログインの資格を継承し、Dotに鍵を渡す必要がない。羽衣ちゃんが確認するのはアカウント/リージョン確認結果、権限不足の操作名、非機密試験出力のみ。
- 予算目安$2、$0.50警告候補、保持/終了削除、専用OAuth IdPの選択、別々のsubject/audience/scope、両クライアントのAuthorization Code+PKCEおよび公式callback/discovery対応、Grok書込承認、試験上限7日・一依頼30分を本人と確認。具体的なIdP/料金/認証方式未確定なら、AWS資源作成はまだ行わない。
- AWS管理者のMFA、ルート回復手段、費用通知はユーザー自身が設定する。Budget/CloudWatch alarmはハード予算上限ではない。新規アカウントLambda同時実行クォータも確認し、予約同時実行1×2を設定できないときは削減や制約解除をせず停止。

### root確認済みの今回

2026-12-30 JST：本人は未使用AWSアカウントのrootログインであると確認、東京リージョン利用可。MFAの登録状態は公式Console上で本人が「セキュリティ認証情報」→MFAの登録済み表示を確認する。登録がなければ公式手順で登録を済ませる。秘密・OTP・QR・アカウントIDの共有は不要。管理用IDはAWS推奨のIAM Identity Center/短期資格を優先。ただし単一空アカウントの最小pilotで組織設定を拡張しない場合、次の本人専用コンソールIAM userを一時管理用IDの代替とする（本人の選択、承認後のみ）。

1. rootでIAM → ユーザー → ユーザーを作成。例 `assistant-bridge-bootstrap-admin`。AWS管理コンソールへのアクセスを有効にしIAM user方式を選択、本人だけが受け取る初期パスワードと初回変更を設定。初回は管理権限なし、アクセスキーは作成しない。
2. 本人が別の認証セッションからIAM user用サインインURLで初回パスワード変更。root側のIAM user詳細 → セキュリティ認証情報 → MFAデバイスの割当を用い本人用MFAを登録し、IAM userの再ログインでMFA成立を確認。パスワード/MFAの値を羽衣ちゃんに渡さない。
3. 本人の委任管理に必要な権限をその後だけ付与（初回bootstrapに一時管理用IDを使用する場合でも本人専用、一時用途、後工程の最小role権限に切り替える。アプリやDot/Botには管理権限を与えない）。以後rootを日常操作に使わず、東京の公式CloudShellで本人の認証セッションを継承し、長期アクセスキーを発行しない。設定完了は分類/MFA成立のみ共有可。pilot初回資源作成のgateとは別。
4. 公式AWS手順：[root MFA](https://docs.aws.amazon.com/IAM/latest/UserGuide/enable-mfa-for-root.html)、[IAM user作成](https://docs.aws.amazon.com/IAM/latest/UserGuide/id_users_create.html)、[MFA割当](https://docs.aws.amazon.com/IAM/latest/UserGuide/id_credentials_mfa_enable_virtual.html)、[初回パスワード変更前の管理権限回避](https://docs.aws.amazon.com/IAM/latest/UserGuide/troubleshoot.html)。現状は案内準備のみ、本人ID追加や設定は羽衣ちゃんから実施していない。

## 1. 必須IAM境界（実環境でAccess Analyzer/実権限照合前）

実行者とアプリのLambda roleは別。既存ユーザーや他のアプリroleに何も追加しない。本人の短期MFA管理者は以下の専用IAM bootstrapのみ実施し、委任先は期限付き最小権限。CloudFormationは専用service roleを必須とし、呼出者の権限を引き継ぐ方式は採用しない。

### 固定runtime permissions boundary

`iam-boundaries.json` は `dot` / `bot` 各managed policy documentのオフライン原本。root/bootstrap担当は承認済みの非秘密値 `__ACCOUNT_ID__`（12桁）、`__STACK__`（専用stack名）、`__FEED__`（専用feed）、`__PILOT_END_ISO__`（UTC ISO終了時刻）を置換し、置換漏れ・IAM文書サイズ・リソース名・日時を確認する。policy名 `${STACK}-dot-boundary` / `${STACK}-bot-boundary`、path `/assistant-bridge/` の2件だけを、stack作成前に本人管理者が作成する。初回の承認でも、既存の同名policyを上書きしない。

- `template.json` はruntime role 2本に固定ARN `arn:${AWS::Partition}:iam::${AWS::AccountId}:policy/assistant-bridge/${AWS::StackName}-dot-boundary` / `-bot-boundary` を必ず設定。Dot/BotのLambda function、IAM role（path `/assistant-bridge/`）、log group（`/aws/lambda/`）の名前は `${STACK}-dot` / `${STACK}-bot`。表は `${STACK}-ledger`。DDB partition値 `partner#${FEED}`。
- Allowは専用表とpartitionの各role必要操作、role専用log stream、Dotのみ専用SSM parameterとAWS管理SSM keyの限定復号（後述）。すべて `aws:CurrentTime` の終了前条件。既定拒否だけでなく、許可外action、他表/partition/log/secret、直接KMS復号、時刻不明/期限後を明示Deny。BotはSSM読取り/KMS復号を明示Deny。
- 専用CFN service roleはCreateRole時に各role ARNへ対応するpermissions boundaryの完全一致条件を付け、runtime roleへのPassRole (Lambdaサービス限定)と専用inline policy管理だけを許可。PutRolePermissionsBoundary/DeleteRolePermissionsBoundary、managed-policy version作成/更新/default切替/削除、他roleやbootstrap/adminに対する変更を許可しない。
- 期限付きoperatorは専用stack/change-setと専用CFN service roleのPassRoleのみで、runtime role、managed policy、boundaryの付与・除去・version変更・直接role assume、secret読取りを許可しない。終了cleanupはruntime roleが確実に消滅した後、本人bootstrap管理者（または別の明示承認済み期限付きcleanup担当）が利用者なしの2件だけをDeletePolicyする。deployerに汎用DeletePolicyを与えない。
- IAM permissions boundaryは単独では権限付与しない。runtime inline policyとの積集合、resource-based policyによるrole session直接許可は明示Denyで防ぐ設計。管理者自体の改変やAWSサービス全体の隔離を保証するものではない。実機IAM policy validation・否定試験は初回作成gateの条件。


| 主体 | 許可範囲 |
|---|---|
| 本人初回の管理者 | IAM初期設定、MFA、必要ならIdentity Center、予算/通知、以下の専用実行roleのbootstrap。root以外の管理者で後工程を行い、Dotへ共有しない。 |
| 期限付き本人の操作主体 | 東京・専用S3 staging bucket/指定object版、専用CloudFormation stackに限定したCreateChangeSet/DescribeChangeSet/ExecuteChangeSet/DescribeStacks/ListStackResources/DeleteStack等。専用CFNサービスrole一つだけiam:PassRole (iam:PassedToService=cloudformation.amazonaws.com)。ConsoleのCloudShell起動に必要なsession/actions、および本人が使う専用SSMパラメータの作成/削除。 |
| 専用CFNサービスrole（必須） | trust cloudformation.amazonaws.com。専用命名prefixのlambda:CreateFunction/UpdateFunctionCode/UpdateFunctionConfiguration/AddPermission/RemovePermission/PutFunctionConcurrency/DeleteFunctionConcurrency/DeleteFunction/GetFunction/ListTags/TagResource/UntagResource、logs:CreateLogGroup/PutRetentionPolicy/TagResource/UntagResource/DescribeLogGroups/DeleteLogGroup、dynamodb:CreateTable/DescribeTable/TagResource/UntagResource/ListTagsOfResource/UpdateTable/DeleteTable等、専用runtime role 2本に対するiam:CreateRole/GetRole/PutRolePolicy/GetRolePolicy/DeleteRolePolicy/TagRole/UntagRole/DeleteRoleとiam:PassRole (iam:PassedToService=lambda.amazonaws.com)、stagingオブジェクトのGetObjectVersion/GetObject。API Gateway v2は本人bootstrapが `--disable-execute-api-endpoint` で事前作成した専用HTTP API idだけを使う。専用service roleはこのIDのstage/route/integration/authorizer等配下だけに限定し、API新規作成・API endpointの開閉は許可しない。初回審査で必要なlist/read actions、tag API・条件対応・dependent actionsを公式Service Authorization Referenceで照合し、どうしてもresource指定非対応の操作だけregion/account条件付き最小Wildcard。別途CloudFormation roleを継続使用すると、そのstackを操作可能な他主体もそのroleを使えるため、stack権限も本人に限定。 |
| Dot Lambda role | 指定した一つの表の `partner#<FeedId>` に対するGetItem/PutItem/UpdateItem（取引は構成操作権限を使用）、自身のlog group stream、`/assistant-bridge/<FeedId>/webhook` のGetParameter、およびSSM経由・同一parameter暗号化context・`alias/aws/ssm` のみのKMS Decryptを許可。直接KMS/任意invoke/role管理/S3/他parameterは不可。 |
| Bot Lambda role | 同表・同一partitionに対するGetItem/PutItem/ConditionCheckItem、自身のログのみ許可。Update/Delete/Scan/Query、SSM秘密読取り、KMS decrypt、他の操作を許可しない。 |
| OAuth利用者 | 実AWS IAMアクセスキーは一切配布しない。短期access tokenによる特定role MCPのみ。issuer/audience/subject/scope/expを検査、JWT audience代替client_idだけで済ませない。 |

上記は操作の種類を列挙した設計であり、AWSのdependent actionsやIAM条件対応を実機確認した完結policyではない。一時bootstrapのためにAdministratorAccessをLambda、Bot、Dot、長期運用roleへ付けない。専用CFNサービスroleと期限付きoperator権限を最小構成で事前準備し、そのrole以外へのPassRoleや直接リソースの作成をoperatorに付与しない。作業後はoperatorセッション終了と権限停止を確認する。権限エラーが出た際は操作/リソースを記録して最小差分を別承認し、無条件拡大しない。

SSM Standard SecureStringはCFN parameterに平文を渡さないためstack外の専用名に限る。既定AWS管理鍵 `alias/aws/ssm` は同一アカウント内のKMS decryptを広く許すため、隔離はSSM読取りIAMとrole別permissions boundary、専用空アカウント、管理者限定に依存する。DotのKMS Decryptは同アカウント東京のAWS管理 `alias/aws/ssm`、`kms:ViaService=ssm.ap-northeast-1.amazonaws.com`、`kms:EncryptionContext:PARAMETER_ARN` が専用parameterと完全一致する場合のみAllowし、他は明示Deny。KMS鍵ARNはAWS管理鍵の初回生成前には決まらないため東京アカウント内 `key/*` にalias/context/経由サービス条件を重ねる。実際のAWS管理鍵・条件互換は初回で確認、成立しなければ停止し条件を弱めない。強い鍵単位の分離や別の管理者が必要な場合は別途CMK/Secrets Managerと費用を評価し、初期案をそのまま使わない。高スループット/Advanced tierへ変更しない。

## 2. 固定artifactと変更セット（条件確定・初回作成承認後のみ）

CloudShellに非秘密の固定ZIPとtemplateをアップロードし、Git SHA/ZIP SHA256を事前確定。専用stack名 `assistant-bridge-p1-<試験識別子>`（52字以下、他用途と重複不可）、専用feed同名、専用staging bucket（東京、block-public-access全true、SSE-S3、Versioning Enabled）を決定する。本人bootstrap担当は同じ条件確定・実資源作成承認の後、専用HTTP API `${STACK}-api` を `DisableExecuteApiEndpoint=true`、stage/routeなしで作成し、付与した Purpose=AssistantBridge/Feed タグ・正確なAPI ID・アカウント/リージョンを非機密台帳に保存する。`ApiId` はCFN parameterとして固定し、service roleのAPI権限をそのIDに拘束する。CFNはAPI本体の作成/削除/endpoint開閉を管理しない。APIの開閉は本人の別の限定gateで実施する。以下は操作例（変数は本人が非秘密の固定値で設定、実行には別途承認が必要）。

```bash
set -euo pipefail
export AWS_REGION=ap-northeast-1 AWS_DEFAULT_REGION=ap-northeast-1
export AWS_PAGER=""
aws sts get-caller-identity
# ZIPとtemplateのSHA256を事前確定値に照合、異なる場合は中止
sha256sum partner-pilot.zip template.json
# BUCKETは専用・事前設定済み、SHAは照合済みの64桁ZIP hash
KEY="assistant-bridge/${SHA}.zip"
aws s3api get-bucket-location --bucket "$BUCKET"
aws s3api get-public-access-block --bucket "$BUCKET"
aws s3api get-bucket-versioning --bucket "$BUCKET"
VERSION=$(aws s3api put-object --bucket "$BUCKET" --key "$KEY" \
  --body partner-pilot.zip --server-side-encryption AES256 --query VersionId --output text)
test "$VERSION" != None && test "$VERSION" != null && test -n "$VERSION"
printf 'artifact key=%s version=%s\n' "$KEY" "$VERSION"
```

実artifact versionとnonsecret OAuth設定を確認してCloudFormation parameter JSON（AWS CLIのParameterKey/ParameterValue形式）を用意する。含める値は `PilotApproved=YES`（別承認成立時のみ）、`MetadataEnabled=NO`、`IngressEnabled=NO`、`DispatchEnabled=NO`、`FeedId`、`ApiId`（閉鎖済み専用API）、`PilotStartEpoch/PilotEndEpoch`（UTC、max 7日）、`ArtifactBucket/ArtifactKey/ArtifactVersion`、`DotIssuer/Audience/Subject/Scope` と `BotIssuer/Audience/Subject/Scope`。URLやWebhook秘密は絶対に含めない。

```bash
# STACK, CHANGE は承認済み専用名。初回CREATE、次の段階はUPDATE
aws cloudformation validate-template --template-body file://template.json
aws cloudformation create-change-set --stack-name "$STACK" --change-set-name "$CHANGE" \
  --change-set-type CREATE --template-body file://template.json \
  --parameters file://parameters.json --capabilities CAPABILITY_NAMED_IAM \
  --role-arn "$CFN_SERVICE_ROLE_ARN"
aws cloudformation wait change-set-create-complete --stack-name "$STACK" --change-set-name "$CHANGE"
aws cloudformation describe-change-set --stack-name "$STACK" --change-set-name "$CHANGE"
# 変更セットの対象・名前・費用・権限を承認内容と照合した後だけ
aws cloudformation execute-change-set --stack-name "$STACK" --change-set-name "$CHANGE"
aws cloudformation wait stack-create-complete --stack-name "$STACK"
aws cloudformation list-stack-resources --stack-name "$STACK"
```

専用CFN service role ARNは必須、指定漏れや別roleなら停止。テンプレート初期では承認NOのため何も作らない。承認YES・Ingress/Metadata/Dispatch NOの初回は専用DDB、Lambda2、log group2、role2のみ。S3 staging、SSM、OAuth、費用通知はstack外であり、実作成前に個別確定する。HTTP API本体は本人bootstrapによる閉鎖済み専用品が存在するが、stage/route/metadataはまだ存在しない。

## 3. 公式認証・一往復の段階

1. 本人が選んだ正式OAuth IdPとのsubject/aud/scope別トークン、署名/JWKS、PKCE S256、callbackとresource bindingの両クライアント互換性を確認。認証設定やsecretは本人が各公式Consoleに直接入力し、チャット/ログ/argv/CloudShell履歴/CloudFormation parameter/Gitに貼らない。PKCE実接続はオフライン検査とは別。静的Bearerだけに置換するための認証緩和は行わない。
2. **metadata gate**: HTTP APIのendpointをまだ閉じた状態で、同じstackの変更セットでMetadataEnabled=YES、IngressEnabled/DispatchEnabled=NO。stage/route一覧がmetadataの正確な2ルートのみと確認後、本人が限定gateで当該API endpointを開く。$default stage、正確な `GET /.well-known/oauth-protected-resource/mcp/dot` と `.../bot` のみ匿名到達、responseはresourceとissuer等の公開OAuth metadataのみ。root/default/CORS wildcard/汎用proxyはない。存在しないパスやmethodは拒否。API Gateway JWT拒否時のWWW-AuthenticateにMCPのresource_metadataが付与される保証はないため、公式クライアントで実際にdiscoveryできない場合は停止。authorization-server metadataはIdPの正規公開URLであり、このLambdaはIdPではない。
3. **data gate**: 正式接続準備後、IngressEnabled=YES、DispatchEnabled=NO。HTTP API endpointを一度閉じ、変更セットを適用・期待ルートと権限を検査してから本人が再開する。同じAPIの `POST/GET /mcp/dot`、`POST/GET /mcp/bot` を別JWT authorizerで追加。tools/discover/list等・GETの拒否・401および割当違いのJWT拒否を確かめる。Botはget/submitのみ、Dotはcreate/status/result_getのみ。Dispatcher無効中のcreateは拒否。JWT token本文は記録しない。HTTP API全体1r/sバースト2はベストエフォート制限、Lambda同時実行1/role。CloudWatchにはsecret/bodyを出さない。
4. **secret gate**: 本人が既にAで確認した正式Webhookのみ、`https://api2.cursor.sh` exact host、短命/一回試験用URLとBearer認証。本人がAWS Systems Manager > Parameter Storeの公式Consoleから、Output `WebhookParameterName` の正確な名前にStandard SecureString（AWS managed key）を作成。値は正式なURLとAuthorization値を含むJSON `{"url":"<正式URL>","authorization":"Bearer <試験token>"}`。例はplaceholderのみ。画面で安全入力し、ログ、チャット、出力、コマンド引数に値を載せない。DotのみGetParameter、BotはSSM/KMS拒否、CloudFormationへの秘密指定不要。正式Webhook未成立、secretの形式/host違い、失効・既存routineの停止未確認なら実施しない。
5. **dispatch gate**: 本人の単発合成往復の承認と指定試験IDを記録、期限内にDispatchEnabled=YESを別変更セットから適用。Dotの一回createがrequest ledger登録、claim、固定HTTPS webhook一回発火、Bot公式接続がget/submit、Dotがstatus/result_getで同一ID/digest/receiptの検査。HTTP200はWebhook受付であって完了ではない。書込承認が求められれば本人が公式画面でのみ操作、無人承認と見なさない。認証・時間切れ・通信成否不明は新規発火停止・observe-only。再送しない。結果/失敗を同じ元会話へ通知。M81全体完了や恒久運用開始ではない。

## 4. 停止・削除（初回作成前から承認範囲を決めておく）

試験成功/失敗/不明/期限/費用警告/境界違反などの最初の停止条件で再発火しない。Bot routine停止・公式接続grant失効（両role）を本人が確認。まず本人がこの専用HTTP APIの `DisableExecuteApiEndpoint=true` を設定して物理入口を閉じ、DispatchEnabled/IngressEnabled/MetadataEnabled=NOの変更セットでstage/routeを消す。Lambdaの論理期限は物理資源削除を意味しない。既に開始した発火があれば短いLambda timeoutまで待って状態観測、再送なし。DDBの一件sentinelは期限で自動消去せず、これを削除しての再起動を許さない。

まず専用stackの一覧/物理ID・WebhookParameterName・staging key/versionを非機密台帳に保存したうえで、承認済み専用試験だけを削除。S3専用bucketを削除する場合は object versions/delete markersを一件ずつ台帳と照合し、他用途のobjectがあれば停止する。既存の他資源に対する再帰削除やaccount全体の削除は禁止。

```bash
# DISPATCH/Ingress/Metadata閉鎖済み、routine/grant失効・状態観測後。
aws cloudformation list-stack-resources --stack-name "$STACK"
aws cloudformation delete-stack --stack-name "$STACK"
aws cloudformation wait stack-delete-complete --stack-name "$STACK"
# 正確な専用 parameter name と object version の削除のみ（初回に記録されたもの）
aws ssm delete-parameter --name "$WEBHOOK_PARAMETER_NAME"
aws s3api delete-object --bucket "$BUCKET" --key "$KEY" --version-id "$VERSION"
aws s3api list-object-versions --bucket "$BUCKET" --prefix "$KEY"
# bucket完全空で今回専用と照合済なら、別途 delete-bucket
```

CFNのstage/route/role/Lambda/table/log groupが消え、専用HTTP API本体（stack外、正確なIDのみ）を本人bootstrap担当が削除したこと、S3 exact object版/SSM試験secretが無いことを個別確認する。stack削除ロールバック、SSM/S3残存、専用OAuth client/user pool/credential、試験専用サービスrole、対応runtime role消失確認後の専用permissions boundary 2本、operatorの期限付き権限、費用警告、CloudShellに残した非秘密作業ファイル等は対象・担当を記録して個別消去。AWS管理鍵を削除しない。CloudTrail/billingの監査記録や反映遅延は試験データ消去とは別で、請求がまだゼロと断定しない。継続稼働は別承認。

## 公式仕様参照

- [AWS root/IAM best practice](https://docs.aws.amazon.com/IAM/latest/UserGuide/best-practices.html)、[CloudShell IAM](https://docs.aws.amazon.com/cloudshell/latest/userguide/security_iam_service-with-iam.html)、[CFN service role](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-iam-servicerole.html)
- [API Gateway HTTP JWT](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-jwt-authorizer.html)、[HTTP API exact route](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-develop-routes.html)、[DynamoDB transaction IAM](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis-iam.html)
- [SSM SecureString](https://docs.aws.amazon.com/systems-manager/latest/userguide/secure-string-parameter-kms-encryption.html)、[AWS managed SSM keyの制約](https://docs.aws.amazon.com/systems-manager/latest/userguide/ps-restrict-decryption.html)

- [IAM permissions boundary](https://docs.aws.amazon.com/IAM/latest/UserGuide/access_policies_boundaries.html)、[KMS condition keys](https://docs.aws.amazon.com/kms/latest/developerguide/conditions-kms.html)
