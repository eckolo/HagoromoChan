# AssistantBridge 第1フェーズ：本人作業手渡し（未実行）

本書はM81の開発管理内にありますが、実AWSの名前はすべて機能名 `assistant-bridge` です。新聞/Dropbox経路、既存SSP、他資源は扱いません。実AWS構築の承認後だけ実行する候補です。管理用IAM `admin` は継続利用し、アクセスキー作成・秘密共有・AdministratorAccess付与はしません。

## A. 先に決めること

- 確認済み：未使用AWSアカウント、東京、本人のrootログイン、汎用 `admin` のMFA登録とログイン。root MFA登録済み表示を本人が確認。Lambda unreserved concurrencyが102以上、管理用IDの権限範囲と試行終了日を確認。所有者が作成を明示許可するまでは実行しない。
- 月平均$1/日条件、7日総額運用目安$2、警告$0.50の候補、保持・物理削除条件、選択する正式IdP、試験用ユーザー/両接続のcallback/認可を確定。見積は税・IdP/Grok等別で約$0.074、任意alarm込み$0.174、同回数全15秒timeout $0.182（alarm別）。閉鎖先行HTTP APIには待受stage/route無し、リクエスト課金型のためアイドルAPIそのものの月額固定費を想定しないが実測請求ではない。S3数十MB一時保管は見積内、IAMポリシー分割は文字数制約のためでIAM課金リソース追加ではない。警告は強制上限ではない。
- 権限確認済みPreflightの名前は `AssistantBridgePreflight` を使用。旧 `M81Preflight` が同一の予備読取り用として存在する場合だけ許容する。既存adminの他権限がある場合はそれを勝手に消さず停止。

## B. 本人のroot作業：採用・作成gateの成立後の一度だけ

固定候補から作成した非秘密手渡しファイル（`bootstrap_owner.py`、`bootstrap_policy.py`、`prepare_operator.py`、`template.json`、`iam-boundaries.json`、`partner-pilot.zip`、本書）をrootで開いた東京CloudShellへアップロード・展開。固定SHAは別途羽衣ちゃんの手渡し値と照合。長期アクセスキー・aws configure・認証秘密・Grokキーの入力は必要ない。次はCognito選択時の例で、他IdP採用時は `--identity-mode external`。本人が正式承認したタイミングのみ一回実行。local時間で期限を延長しない。

```bash
# 固定配布物を展開したディレクトリで実行。最初に手渡しファイルのSHAを照合。
sha256sum -c SHA256SUMS.txt
SUFFIX=$(python3 -c 'import secrets; print(secrets.token_hex(5))')
STACK="assistant-bridge-p1-${SUFFIX}"
python3 bootstrap_owner.py --bundle . --output "owner-${SUFFIX}" \
  --stack "$STACK" --days 7 --identity-mode cognito \
  --template-sha256 7d6855d9199d48c2ad0d7dda428469c3225e6fde50e6124db59eb90284b7d270 \
  --boundary-sha256 e06a397497baf2235bbcb6bce7a7e6fd2fff72d7f96f9a4b790f14b60edbbba8 \
  --zip-sha256 fa39cf5540a5a08cd17d58a38137c29e81910e2e7b0c00607eb41f960ce6d3a9
```

最初はrootの本人確認・MFA登録有無、adminのMFA登録・アクセスキー無し・予備権限だけ・Lambda quota・名前衝突を読み取り確認する。作成内容を表示し、実作成に個別合意済みの場合だけ表示どおり `CREATE assistant-bridge-p1-...` と入力する。AWS CLIの自動再試行は1attemptに固定。

作成内容は閉鎖API（endpoint disabled、stage/route/integration/authorizer無しをID/名前/種別/タグごとに確認）、専用東京S3 bucket（block-public-access、SSE-S3、versioning、固定版ZIPと物理ID/期限/資産を制約したテンプレートを正本SHAとVersionIdで照合）、選択時のみ閉鎖Cognito Essentials pool（自己登録禁止、domain/client/user/DCR無し）、2つのruntime境界policy、CFN専用deployment roleと3つのact限定policy、既存adminの期限/MFA限定managed grant 3本（専用Cognito選択時は4本）。IAM policyはAWS側Access Analyzer ValidatePolicyでERROR/SECURITY_WARNINGなら付与前に停止し、実権限評価未確認のまま広げない。APIの物理IDが分かってからpolicyを生成するため東京全APIのchildに対するwildcardは不要。

成功時に `PASS: closed API/bootstrap verified` のみ確認し、rootからログアウト。 `owner-.../binding.json` だけを本人のadmin CloudShellへ個人的にダウンロード/アップロード。private-journal.jsonl、生成policiesは本人側に保持。実IDはチャットへの共有不要。root sessionで秘密入力/外部Webhook/CFN stack/routeを作成しない。失敗時は再実行せずlocal journal・exact name/IDから観測、閉鎖維持、途中の残資源の片付けを本人と確認。S3 versioning初回有効化の反映遅延にも留意し、version付きchecksum読戻しが成立しなければ中止（勝手な再uploadなし）。未完了のroot作成は管理者で確実に片付ける別手順であり、実測前に自動復旧を断定しない。

## C. OAuth接続を先に確定（BのCognito採用の場合）

- 提案はEssentials、専用閉鎖pool、2人の本人管理のローカル認証主体（羽衣用/文鳩用）、role URL別 resource identifier/scope `.../mcp/dot/operate`、`.../mcp/bot/operate`、authorization code + PKCE S256、短命access token。独自ドメイン/M2M/client_credentials/公開DCR/自己登録/不要なSMS・email/有料Plus機能なし。実2MAUは現行の直接ログイン10,000人/月無料枠の条件内なら$0見込み、アカウント固有枠・実請求・別料金は要確認。
- Cognitoはmanaged loginでresource bindingが利用できるEssentials以上を選ぶ。roleのリソースURLを `resource` として要求した実access tokenで `aud` が当該URL、iss/sub/scope/expが一致する必要がある。client_idのみやID tokenへの緩和はしない。
- OpenAI側は公式Predefined OAuth clientまたはCIMDを候補とし、CognitoのCIMDはpublic client（token endpoint auth none）のみ。実際のChatGPTの公式CIMD metadata URL/redirectを正規UIで確認し、exact URLの規則だけを専用app clientへ登録する。CIMD非対応の場合は正規接続UIがmanual/predefined clientを提供することを確認する。Grok側のOAuth code/PKCE/resourceの実対応・callbackは文鳩/本人経由の公式設定で確定。open DCRは採用しない。どちらか不成立なら段階停止、未認証/静的鍵アドホック代替で回避しない。
- ownerの専用pool ARNに限る権限で、adminは限定のdomain (managed login v2)、各resource server、2人のユーザー、role別client/CIMD policyを本人が承認した手順で登録。CLIでの設定を採用するなら最初に公式仕様・callbackを読み合わせる。userは `AdminCreateUser --message-action SUPPRESS` を用い、勝手な招待を送らない。パスワード/MFA/アクセストークンは本人が公式UIまたは安全入力、Git/チャット/argvへ載せない。実tokenの必要claimの一致/不一致のみ本人が確認、原tokenは共有不要。IAMだけでapp clientのgrant typeをすべて強制できるとは断定せず、bootstrapは `UpdateUserPool` や他pool作成を許さず、DCR off/role別scope/no M2Mを実際に読戻す。
- 外部IdP既存利用ならCognito権限・poolなし。issuer、2 subject、scope、aud role URLを正式トークンが満たす条件を同じgateで確認。

## D. 本人admin操作：rootは以後不要（通常終了まで）

adminでMFAログイン、東京CloudShell起動。binding.json とコードを本人が転送する。 `aws iam get-role --role-name "$STACK-deployment" --query 'Role.Arn' --output text` のMFA条件付き読取りが成功することを先に検証（STS GetCallerIdentityだけではMFAコンテキストを証明しない）。実MFAコンテキスト拒否は停止し、条件を緩めない。role/namespace=exact binding、IAM policyはrootのみが作成済み。本人が接続方式と対象を確定した状態を `auth.json` に保存（Cognitoなら以下の2つの非秘密subject IDのみ。値をチャットに送らない）。

```json
{"DotSubject":"<本人が専用poolで読戻した羽衣用sub>","BotSubject":"<文鳩用sub>"}
```

```bash
python3 prepare_operator.py --binding binding.json --auth auth.json --output private-operator
source private-operator/private-operator.env
aws iam get-role --role-name "$STACK-deployment" --query 'Role.Arn' --output text
```

作成からdispatchまでは5つの固定段階。 `initial` で既存閉鎖APIにroute/stageは作らずDDB/2 Lambda/ログ/境界付きroleのみ作成（実IAM拒否、root変更セット以外、残存API不一致は停止）。 `metadata` でexact GET metadataだけ、`ingress` でJWT付きデータ経路、 `dispatch` は書込承認の実確認後一回だけ、`close` は停止。API本体はすべてrootで事前作成したID固定、CFNは子のみ管理。下の例はinitialのみ、続く段階は各gateの承認後に `PHASE` と `KIND` を変える（UPDATE）。変更セット確認の前にexecuteしない。固定版S3 TemplateURL/role ARN/stack名/変更セット名以外はIAMで拒否。

```bash
export AWS_REGION=ap-northeast-1 AWS_DEFAULT_REGION=ap-northeast-1 AWS_PAGER="" AWS_MAX_ATTEMPTS=1
PHASE=initial; KIND=CREATE; CHANGE="$STACK-$PHASE"
aws cloudformation create-change-set --stack-name "$STACK" --change-set-name "$CHANGE" \
  --change-set-type "$KIND" --template-url "$TEMPLATE_URL" --role-arn "$CFN_ROLE" \
  --parameters "file://private-operator/parameters-$PHASE.json" --capabilities CAPABILITY_NAMED_IAM
aws cloudformation wait change-set-create-complete --stack-name "$STACK" --change-set-name "$CHANGE"
aws cloudformation describe-change-set --stack-name "$STACK" --change-set-name "$CHANGE"
# ここで表示内容を照合・承認後だけ、下を実行。
aws cloudformation execute-change-set --stack-name "$STACK" --change-set-name "$CHANGE"
# 初回はstack-create-complete、後続はstack-update-complete
aws cloudformation wait stack-create-complete --stack-name "$STACK"
aws cloudformation list-stack-resources --stack-name "$STACK"
```

metadata/ingress stage作成後に、別承認を受けた同一API IDだけ `aws apigatewayv2 update-api --api-id "$API_ID" --no-disable-execute-api-endpoint`（読戻し DisableExecuteApiEndpoint=false）。metadata段階では公開GETのexact2パスのみ、ingressでrole別JWT、DispatchEnabledはNO。書込toolのreadOnly偽装をしない。正式OAuth両者のdiscovery/PKCE/signature/token claims、role違い/未認証拒否、認証済みdiscover/list、書込承認画面の有無を先に確認する。API Gatewayが401チャレンジを返す実仕様とクライアント互換性は未実証。接続不明は新規実行しない。

秘密は正式単発Webhook承認が成立した後、正確な `$WEBHOOK_PARAMETER` にのみStandard SecureString（AWS managed key、overwriting false）。ownerのrootやChatGPT/SSPに秘密を貼らない。本人の公式Parameter Store UIが権限不足の場合、値の安全入力手順を別に確認。Grok URL/BearerのJSONは専用Dot Lambdaのみ復号、Bot explicit deny。正式書込承認後だけdispatch stageを一回選択し、合成依頼UUID、expiry、結果digest/receiptを同一元会話で検証。HTTP200は受付。unknownなら再送なし、結果取得による観測のみ。

## E. 停止・片付け（試験期限前に開始、cleanup猶予24h）

まず文鳩routine停止と両クライアント資格失効/登録解除を本人が確認。API endpointを**一番先に**disabledにし、同一ID/名前/タグとdisabled=trueをGETで確認。必要ならLambdaの既に開始した15秒timeoutを待ち観測。期限前ならcloseの変更セットで子経路を消す。期限後も新規作成は禁止、cleanup権限のみでstack削除に進める。期限・意図せぬ権限/料金/外部動作・成否不明時は即停止し再発火をしない。

```bash
aws apigatewayv2 update-api --api-id "$API_ID" --disable-execute-api-endpoint
aws apigatewayv2 get-api --api-id "$API_ID" --query '{id:ApiId,name:Name,closed:DisableExecuteApiEndpoint,tags:Tags}'
# id/name/tags/closed=true一致確認後のみ、同じstackを削除
aws cloudformation list-stack-resources --stack-name "$STACK"
aws cloudformation delete-stack --stack-name "$STACK" --role-arn "$CFN_ROLE"
aws cloudformation wait stack-delete-complete --stack-name "$STACK"
# exact対象を観測し残存stack/role/function/tableがないこと確認。不明時は停止
aws apigatewayv2 delete-api --api-id "$API_ID"
# get-api exact IDがNotFoundになったことを個別確認
# secretが今回実際に作成された場合のみ、記録と名前を照合後
aws ssm delete-parameter --name "$WEBHOOK_PARAMETER"
# exact GetParameter(decryption false)でParameterNotFound確認。値の出力はしない。
```

Cognito選択時は同一専用poolのユーザー2人のglobal signout/disable、CIMD policy/clients/domainをexact取得済みIDで止め、専用poolを削除。余分なユーザー/アプリがあれば中止。外部IdPは選択した本人側だけを失効し、既存IdP自体を消さない。DDB sentinelを消して再試験しない。

専用S3 bucketのobject versions/delete markers全量を確認し、今回の2つのexact key/version以外は触れず中止する。既存他資源の再帰削除はしない。専用bucketが空であることを確認して削除。
```bash
aws s3api list-object-versions --bucket "$BUCKET"
# 台帳記録の2版のみに一致してから
aws s3api delete-object --bucket "$BUCKET" --key "$ZIP_KEY" --version-id "$ZIP_VERSION"
aws s3api delete-object --bucket "$BUCKET" --key "$TEMPLATE_KEY" --version-id "$TEMPLATE_VERSION"
aws s3api list-object-versions --bucket "$BUCKET"
# 完全に空なら
aws s3api delete-bucket --bucket "$BUCKET"
```

runtime roleがCFNから物理削除されてから専用deployment role/boundary/policiesを削除。既存admin・そのMFA・preflightを巻き込まない。managed policy名は文字数上限のため分割しているが、各resource exactかつ有限。adminにはIAMのCreate/Put/Update/Attach権限を与えない。CFN role自身も境界/自身のpolicy変更権限は無し。
```bash
aws iam list-attached-role-policies --role-name "$STACK-deployment"
# exact3本一致後のみ
for ARN in "${DEPLOYMENT_POLICIES[@]}"; do
  aws iam detach-role-policy --role-name "$STACK-deployment" --policy-arn "$ARN"
  aws iam delete-policy --policy-arn "$ARN"
done
aws iam delete-role --role-name "$STACK-deployment"
for ARN in "${BOUNDARY_POLICIES[@]}"; do aws iam delete-policy --policy-arn "$ARN"; done
aws iam list-attached-user-policies --user-name admin
# exact pilot grantsのみ。無関係な既存ものは変更しない。cleanup grant最後。
for ARN in "${OPERATOR_GRANTS[@]}"; do aws iam detach-user-policy --user-name admin --policy-arn "$ARN"; done
```

最後のdetach成功で有限grantの権限はなくなる。未付与のoperator managed policyオブジェクトは権限ゼロ・費用無し、期限条件付きであり、次に本人がroot/正式管理権限を使う機会にexact ARNだけ削除可能。自分に再付与/任意更新する権限を与えないことを優先し、このためだけのroot戻りは必須にしない。本人の予備 `AssistantBridgePreflight`（または旧 `M81Preflight`）は作業照合時に確認した一致物だけ後日撤去可能、admin本体と無関係権限は保持。期限超過/削除失敗/権限拒否は自動拡大や別stackへの変更をせず、root ownerの復旧を具体的に案内。

## 公式参照（実環境ではない）

- [AWS CloudShell IAM](https://docs.aws.amazon.com/cloudshell/latest/userguide/security_iam_service-with-iam.html)、[MFA condition](https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_policies_condition-keys.html)、[Permissions boundary](https://docs.aws.amazon.com/IAM/latest/UserGuide/access_policies_boundaries.html)、[PassRole](https://docs.aws.amazon.com/IAM/latest/UserGuide/id_roles_use_passrole.html)、[IAM action/condition](https://docs.aws.amazon.com/service-authorization/latest/reference/list_iam.html)
- [CloudFormation service role](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-iam-servicerole.html)、[CFN action/condition](https://docs.aws.amazon.com/service-authorization/latest/reference/list_cloudformation.html)、[API Gateway v2 action/condition](https://docs.aws.amazon.com/service-authorization/latest/reference/list_apigatewayv2.html)、[APIタグ継承の境界](https://docs.aws.amazon.com/apigateway/latest/developerguide/apigateway-tagging-supported-resources.html)
- [Cognito resource binding](https://docs.aws.amazon.com/cognito/latest/developerguide/cognito-user-pools-define-resource-servers.html)、[機能tier](https://docs.aws.amazon.com/cognito/latest/developerguide/cognito-sign-in-feature-plans.html)、[CIMD](https://docs.aws.amazon.com/cognito/latest/developerguide/cognito-user-pools-client-id-metadata.html)、[DCR security](https://docs.aws.amazon.com/cognito/latest/developerguide/cognito-user-pools-dynamic-client-registration.html)、[料金](https://aws.amazon.com/cognito/pricing/)、[OpenAI plugin auth](https://developers.openai.com/plugins/build/auth)
- [API Gateway料金](https://aws.amazon.com/api-gateway/pricing/)、[S3料金](https://aws.amazon.com/s3/pricing/)、[Lambda JWT authorizer](https://docs.aws.amazon.com/apigateway/latest/developerguide/http-api-jwt-authorizer.html)
