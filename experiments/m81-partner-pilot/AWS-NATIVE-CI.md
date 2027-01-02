# AssistantBridge: AWSネイティブCI/CDへの移行（検証候補）

2027-01-02 本人方針：通常の更新はGitの固定ソースからAWS側でビルド・試験・版登録・配置を行い、手動ZIP受渡しを繰り返さない。GitHub ActionsによるAWSへのOIDCは今回の主経路に採らず、CodeConnections / CodeBuild / CodePipelineを使う。初期固定一版と新聞・SSPの既存運用は変更しない。

## 1. 責務と段階

| 段階 | 主体・結果 | 配置権限 |
| --- | --- | --- |
| 初回固定試験 | 既存の[分割初回構築](BOOTSTRAP-STAGED.md) と固定手渡し版。まずread-only preflight、その後は個別の本人承認と読戻し | 既存の固定版限定。変更なし |
| AWSネイティブCI基盤 | 東京の専用接続、専用CI artifact bucket/log、CI専用role/境界、build-only pipelineを独立用意 | なし |
| ソースとビルド | CodeConnectionsで正規リポジトリの固定commitを取得、CodePipeline→CodeBuild。テスト・配布候補を生成 | CI bucket内の候補出力のみ |
| 版登録 | 信頼された独立registrarが実pipeline/build成功、source revision、出力のS3正規VersionId・実byte、Git側照合結果と承認を比較。専用release stagingへcreate-onlyで登録 | 限定版登録のみ。CI roleを流用しない |
| 差分と配置 | 既存の[版更新権限](RELEASE-AUTHORITY.md) の閉鎖・移管・旧新版相関、exact changeset、別roleでレビュー・適用・読戻し | 通常コード更新限定。IAM/構造変更/片付けは別工程 |
| 終了 | 自動起動停止、未確定実行は観測、専用CI権限/接続/ログ/版の保全と削除を個別に判断 | 任意の権限増加・削除は禁止 |

本候補は上の**ビルド専用CI基盤・候補生成と独立照合部品**のみ。版登録・配置を自動化する後続アダプタ、実IAM許可評価、適用前後のAWS readbackは未成立。Git pushだけで実アプリを変更する構成は採らない。PRフックやmain更新は将来のビルド専用経路に限り、初回の実動は手動の固定commit一回に限定する。

## 2. 初回の操作順（未実行・候補）

1. 既に渡した固定ZIPのread-only preflightは変えない。初回試験で必要な閉鎖基盤作成、成果登録、IAM委譲、アプリstack・認証ゲートは従前どおり独立する。このCI候補を初回通信の必須条件にはしない。
2. CI基盤は別の承認単位。東京、対象account、予算、運用期限、重複なしを確認。AWS CodeConnectionsでGitHub App接続を作成し、本人が正規画面で対象リポジトリ **eckolo/HagoromoChanだけ** のアクセスを許可する。既存接続を使うなら正規の対象範囲を確認。AVAILABLE、接続ARN、account/region、アプリinstallationを本人側記録に残す。長期PATやAWSキーを必要としない。接続を実際に有効化する操作はこの文書だけでは行わない。
3. 独立のCI名 `assistant-bridge-ci-<10桁hex>` とaccountを確定。bucketは `<CI名>-<account>-ap-northeast-1`。owner一致、東京、public access block・owner enforced・暗号化・versioning・短期保持/削除方針を個別確認。初期versioning後は15分待ちを維持。専用CloudWatch log group `/aws/codebuild/<CI名>-build` を作り、保有期間を確認。既存アプリ側bucket/log group/DB/secretと共用しない。
4. `native_ci_permissions.py` で固定名・account・接続IDからbuildとpipelineの候補trust/policy/immutable境界を生成する。**実付与しない段階での合成生成器**。CodeBuildはCI artifact bucketの読取り/出力と専用logのみ。CodePipelineはそのbucket、exact connection/対象repo、exact CodeBuild project/buildの開始/観測のみ。同一accountのSourceArn/SourceAccount条件、S3所有者、repo condition、role nameを固定。実サービスの提供するcondition key、IAM Access Analyzer/拒否の実結果を別途確認する。現時点のCodePipeline trust条件・アクションの必要十分性は未検証。拒否なら権限緩和を自動実行せず停止して必要最小差分をレビュー。CI roleからIAM/STS AssumeRole/CloudFormation/Lambda/API/SSM/Secrets等のアプリ操作は明示Deny。事前作成ownerの処理、CFNに必要なPassRole・PassConnectionはこれらCI roleに付与せず別の限定構築工程にする。
5. `native-ci-template.json` は **AWS::CodeBuild::Project、AWS::CodePipeline::Pipeline の2資源だけ**。上記の正規既存role/bucket/connectionを同一account/regionの固定名から参照する。変数ExpectedCommitは既定UNSET、DetectChanges=false、Triggers無し、更新時再起動false、10分timeout・単一build。CodePipeline作成そのものがsource取得や初回実行を起こし得るため、IAM/アーティファクト境界・費用・閉鎖確認前には作成しない。CHANGE SET確認→実行→正規readbackは別ゲート。初回の実動は次のような明示固定commitのsource overrideと変数の両方を用いる（CodeConnectionsの実アカウント挙動は未検証）。

```bash
# 実行承認、exact CI名、正規commit、接続確認後のみ。今は実行しない。
aws codepipeline start-pipeline-execution --region ap-northeast-1 \
    --name "$CI_NAME" \
    --source-revisions "actionName=Source,revisionType=COMMIT_ID,revisionValue=$REVIEWED_SHA" \
    --variables "name=ExpectedCommit,value=$REVIEWED_SHA"
```

CodePipeline source actionのCommitId、CodeBuildのCODEBUILD_RESOLVED_SOURCE_VERSION、指定SHAを比較し、不一致/未指定ならpackage生成前に停止。Source ZIPはCodePipeline内部の輸送形式でありユーザーの手作業ではない。環境変数は作業相関用であって権限ではない。同一commit/manifestの検証はAWSの正規実行情報と独立したGit読取りで行い、ソース側スクリプトの自己申告だけを承認材料にしない。PRなどソースから任意コードが実行され得るのでCI専用AWS一時roleはアプリの資格と完全分離し、直接StartBuildや環境変数overrideの権限を一般作業者へ付与しない。実際のCI triggerはまだ設定しない。

## 3. 通常の更新：手作業ZIPをなくす境界

CodeBuildは固定Python 3.12・Git管理の依存exact pins・公式PyPIのwheelから既存 `package_candidate.py` を使い生成。 `native_ci.py` は入力の同一性・列挙したソースのhash、2回の生成byte、派生候補を照合する。**出力候補は配置許可を表さない**。CodePipeline内部のCandidateArtifactが `candidate.zip` と `candidate.json` を保持する。

別の信頼済みregistrarはsource branch由来コードを実行せず、独立してレビュー済み固定実装からAWSの実行ID・source revision・Build SUCCEEDED・source/output S3 object version・manifest・全対象Git file SHA-256を読み取る。既存 `verify_candidate` は信頼済み正規観測の相関・実byte/hashを純粋照合する段階で、AWSからのadapterは後続。独立のレビュー済みhashとの一致・既存code-only template形状を確認後、実CI artifactの中のcandidate.zipを同じAWS account内で取り出し、既存版登録契約に従い専用release bucketへdigest名・If-None-Match・checksum・所有者付きcreate-only PUT、正規VersionId/hashを読戻す。将来的にここもAWSサービス上の専用roleから実施するため、利用者のZIP download/uploadは不要。CI roleに版登録操作を追加しない。CIのS3 bucket内であっても書込み可能なcandidateは不変の承認済み成果物とみなさない。

限定release approverの版バインディング・権限上限の検証、アプリ閉鎖/旧操作停止、厳密な変更セット、必要な本人承認、適用後の実版・遷移role・旧権限の失効・結果を確認する。通常コード更新は既存2 LambdaのCodeだけ、置換なし。適用失敗は旧版の正規readback/rollbackを守り、不明な結果の再実行はしない。AWS CodePipelineのApproval actionを後続配置経路へ導入するなら、固定版と変更セットIDを画面・変数に結びつけ、承認をビルド一時roleや自動処理から切り離す。承認後の別artifact差替えも拒否する。テンプレートや権限境界等の構造変更は別の承認済みIaC手順。Gitにはsecretを載せず、Git SHA/build artifact digest/適用フェーズ/outcomeだけを非秘密記録、実ID/VersionIdはprivate ledgerへ。

## 4. ビルド再現性の発見と修正

現在の固定一版用ZIPは18,554,365 bytes、SHA256 fa39cf5540a5a08cd17d58a38137c29e81910e2e7b0c00607eb41f960ce6d3a9。変更しない。今回、同じGit固定ソースと同じ依存exact pinをPyPIから新規取得し、既存builderで2回生成すると、サイズ・2,923メンバーは一致したがSHA256は 206207bef6a37ab6bfb97dece3605da042c89cdf8dca79a21fac6ae34dfa4fb7 となった。差分はただ1件、jmespath-1.1.0.dist-info/RECORD内の除外済みbin/jp.pyのshebang由来hash/size。実行環境のPythonパスが配布ZIPのdigestに漏れていた。

新しいCI専用canonical builderは既存builderの全wheel/RECORD照合を通した後、**実際に含まれないbin/cacheのRECORD行だけ**除去し、それ以外のRECORD hash/sizeを再検証。ZIP_STORED、順序・日時・属性を固定し、zlib依存も除く。旧固定配布物と新規PyPI依存の両方を同じ正規化に通すと25,714,144 bytes、SHA256 620ab82ac14c5c157eb89dcdf88498cc5616397dfb0a071ab0d7eb680750c2a0 で完全一致。アプリruntimeファイルは変更しない。新規候補用であり旧初回固定ZIPの差替えではない。ビルド先を変えた正規AWSでの再現は後続の実証対象。

## 5. 費用・停止

V2の公式無料枠は月100 action実行分、CodeBuildは対象小型EC2 on-demand月100 build分。無料枠超過・S3/Logs等は別。1回10分・同時1、起動回数は初回一件を明示承認する。候補作成は実費$0（AWSリソース未作成、AWS API未呼出し）。実アカウント枠・既存利用量・東京の単価・S3/Logs/Connection・保持期間の見積もりは実行前に評価。既存7日$2の運用閾値へ追加費用を合算し、別の無制限ルーティンを開始しない。予算超過/期限・不明時は新規起動を止める。GitHub Actionsとの二重ビルドを安易に増やさない。

## 6. オフライン検査（実AWSとは別）

Python 3.12.16、元の68件＋CI単体20件で88/88。正規Gitから取得した既存19ファイルのblob一致。東京向けcfn-lint 1.64.0 exit 0。source mismatchガード、runtime RECORD hashチェック、自動trigger無効条件の独立3負対照は期待どおり失敗し、元byte復元後すべてPASS。正規PyPIからexact wheel closure取得・二重候補生成・独立正規化された前回固定バイトとの一致・候補readback実証。固定旧手渡し物・既存実アプリのIaC・mainは変更しない。

未確認：実接続AVAILABLE・GitHub App installation、AWSのCI IAM/PassRole/PassConnection/actual condition keys、CodePipelineの変数/override・実CodeBuild、実S3 candidate VersionId・registrarアダプタ、配置・rollback・費用実測。DynamoDB Localを伴う既存本体の実動検査はこのCI候補では再実行していない。正式配置前に必要な本体試験と承認を省略しない。

公式一次資料：
- [CodeConnections GitHub](https://docs.aws.amazon.com/codepipeline/latest/userguide/connections-github.html)、[source action / ZIP / DetectChanges](https://docs.aws.amazon.com/codepipeline/latest/userguide/action-reference-CodestarConnectionSource.html)
- [source override](https://docs.aws.amazon.com/codepipeline/latest/userguide/pipelines-trigger-source-overrides.html)、[variables](https://docs.aws.amazon.com/codepipeline/latest/userguide/reference-variables.html)、[CodeBuild environment](https://docs.aws.amazon.com/codebuild/latest/userguide/build-env-ref-env-vars.html)、[runtime](https://docs.aws.amazon.com/codebuild/latest/userguide/available-runtimes.html)
- [CodeConnections IAM](https://docs.aws.amazon.com/service-authorization/latest/reference/list_codeconnections.html)、[CodeBuild confused deputy](https://docs.aws.amazon.com/codebuild/latest/userguide/cross-service-confused-deputy-prevention.html)、[approval action](https://docs.aws.amazon.com/codepipeline/latest/userguide/approvals.html)
- [CodePipeline費用](https://aws.amazon.com/codepipeline/pricing/)、[CodeBuild費用](https://aws.amazon.com/codebuild/pricing/)

## 7. 信頼済み成果物登録アダプタ（検証候補）

目的は、CIのZIPを人がダウンロードせず、同じAWSアカウント内で正規の実行記録に結び付け、レビュー済みのコード成果物だけを後段の版登録へ渡すこと。検証対象を `native_registrar.py` として独立させる。ビルド元の任意コード・CI role・候補manifest自身を登録者として信頼しない。本モジュールには実クライアント生成・実行CLI・権限設定・CloudFormation操作はない。

- 信頼済み登録実装は別固定版で配置する。呼出し側は、東京・アカウント・専用CI名・pipeline version・execution ID・承認済みのGit SHA、公式Gitから独立取得した既存23対象ファイルのSHA-256一覧、別の信頼済み再現ビルドで確定した成果物SHA-256を用意する。Manifestの自己申告から許可値を作らない。実S3 version IDの取得も別の正規読取り。ここでは、source/outputのS3 locationはAPIから導出し、review済みの両VersionIdと唯一の現行版を照合する。CodePipeline APIのlocationはbucket/keyであってVersionIdではないため、両者を同一視しない。
- `GetPipelineExecution` の固定名・version・execution ID・Succeeded/QUEUED・ExpectedCommit・source artifact revision。 `ListActionExecutions` の完全なページング、Source/BuildOnly各1回の正常終了、2 action ID、標準action種別・地域・source repo・revision、source outputとbuild inputの同一S3場所、Build projectとoutput、CodeBuild外部実行ID。 `BatchGetBuilds` は同一アカウント/region/ARN、project、initiator、SUCCEEDED/complete、resolvedSourceVersion、CODEPIPELINE source、output locationと4環境変数の一致を確認する。実際のAWSのoptional項目/alias/出力形式が合わない場合は停止し、実観測でアダプタを見直す。再実行や曖昧な複数actionから選び直しはしない。
- S3は両CI場所・release専用bucketともowner指定・versioning Enabled。全versionページを制限付きで照合し、CIのexact keyに唯一のVersionId・削除marker無し・IsLatestを要求する。GetObjectはVersionIdとresponse長を厳密確認、独立ストリーム読戻し。source ZIPは展開実行せず、正規Git一覧の全23hashを照合する。外側candidate ZIPは候補2ファイルだけ、unsafe/重複/symlink・暗号化・圧縮形式・容量を検査、重複JSON key拒否。既存verify_candidateでsource hash、identity、byte数、独立hash、権限無しのmanifestを照合。再度実行情報・S3 versionを読戻す。source ZIP上限256 MiB、展開メタデータ512 MiB/20,000 entries、参照対象各8 MiB、candidate外側64 MiB、manifest64 KiB。実プロジェクトが超える場合は値をレビューして変更し、盲目的に強制展開しない。
- 版登録の別許可はReview全体のhashに結び付けるが、hash文字列それ自体は利用者認証・IAM権限ではない。実行クライアントの権限・本人承認・期限・費用は別ゲート。release bucketのdigest keyに履歴/markerが一切無いときのみ、IfNoneMatch:*、ChecksumSHA256、ExpectedBucketOwner指定で一度だけPUT。正規VersionIdとchecksumレスポンス、唯一版、exact GET実byte一致を確認する。書込みクライアントのSDK自動再試行は禁止。既存版や成否不明は作り直さず、別途読取り照合して台帳を整合。未確定・外部変動・他historyがある場合は停止。S3管理者との競合を完全排除する契約は未実証、正式用のbucket policy/roleには条件付き作成と削除/別経路を防ぐ境界を別途実証する。
- 返却は `registered_artifact_only`、Git/各action ID/build ID・source/candidate VersionId、外側hash、zip_sha256、zip_version及び `deployment_authorized:false`。次に既存 `release_authority.binding` へ入れる独立template生成・版登録と、既存code-only変更セット審査（2 Lambda Codeのみ）に接続する。ここではテンプレート・変更セット・IAM・配置・承認・rollbackを一切行わない。初回read-only preflight・閉鎖基盤等の既定ゲートを変更しない。

実証：Python3.12.16、既存88 + 新規28 = 116/116。CodePipeline/CodeBuild/S3のAPI形状に基づく合成fixture、ページング、版唯一性、独立hashの偽装、source実byte、owner/ARN/実行相関と、1回の条件付き書込み/読戻し、成否不明後の再実行防止。revision・独立hash・既存marker拒否の3負対照は期待通り失敗、元byteの完全復元後116/116。実AWS API/実資源/費用/自動deployは0。先行の実PyPI再現buildの結果は保持し、新規テストの合成候補は実成果物ではない。次は独立registrarの権限/実行場所、版登録済みZIPから固定template・正規変更セット詳細を接続するアダプタのオフライン検証。正常なAWSレスポンスの実形式・IAM条件・期限制御・SDK自動再試行の無効化は実行前の必須検証。

公式API参照：
- [GetPipelineExecution](https://docs.aws.amazon.com/codepipeline/latest/APIReference/API_GetPipelineExecution.html)、[ListActionExecutions](https://docs.aws.amazon.com/codepipeline/latest/APIReference/API_ListActionExecutions.html)
- [BatchGetBuilds](https://docs.aws.amazon.com/codebuild/latest/APIReference/API_BatchGetBuilds.html)、[CodePipeline変数](https://docs.aws.amazon.com/codepipeline/latest/userguide/reference-variables.html)
- [S3 conditional writes](https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes.html)、[ListObjectVersions](https://docs.aws.amazon.com/AmazonS3/latest/API/API_ListObjectVersions.html)、[GetObject](https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObject.html)、[PutObject](https://docs.aws.amazon.com/AmazonS3/latest/API/API_PutObject.html)

## 8. registrarの独立権限境界候補

`native_registrar_permissions.py` は既存アプリ権限・CI build role・initial bootstrapから独立した観測/登録権限を純粋に生成する。実IAM作成・role attachment/assume・配置はしない。通常のGit更新のたびにrootでZIP手渡しや広い管理権限を要求する構成を避ける。

- 事前のtrusted observerは独立の固定CI pipeline/projectの実行情報と、そのCI artifact bucketの専用prefixの版一覧/バージョニング状態だけを読み取る。artifact payloadの取得・書込み・他bucket・CI起動・アプリ操作は不可。観測結果は後段の独立レビューに渡す。AWSのCodePipeline APIはpipeline resource、CodeBuild BatchGetBuildsはproject resourceを対象にする（Build ARNは受領相関用）。
- registrarには (1) 一度のpilot設定で固定したtrust/outer boundary、(2) 独立の適用承認/観測に基づく、各registrationのexact identity bindingの両方を使用する。outer boundaryはaccount/東京/専用pipeline/project/CI bucketのprefix/専用release bucketの64文字digest様ZIP key、最大7日・期限後拒否に固定。IAM globの `?` は文字種を検証しないため、exact側は独立SHA-256検査と完全なdigest名で絞る。JSON templateはこのroleで書き込めない。CI roleは依然としてrelease bucketに書き込めない。信頼先は専用の別runner role ARNだけ。実runnerの固定配布物、権限・起動者・AssumeRole許可は後続の実行設計で確定させる。
- exact policyは実観測のsource/candidate各key、独立レビュー済み各VersionId、releaseのexact digest key、専用CI名・同一アカウント・東京、最大900秒かつpilot期限内に限定。releaseの作成前VersionIdは未知なのでそのexact digest keyのVersionId指定読取だけ許す。生成時刻と期限はtimezoneをUTCにして比較、aws:CurrentTime欠落・窓前/後を明示deny。STS900秒を要求するが、token期限だけに依存せずAWS評価で窓を閉じる（IAM role MaxSessionDurationの最小設定1hとは別）。両policiesとも制限外actions/resource、誤ったregion/bucket owner、非TLS、誤ったlist prefix、通常GetObject/削除/IAM/PassRole/起動/CFN/Lambda操作を明示拒否。
- S3 writeはIf-None-Match:* 必須、CopyObject由来指定を拒否。条件付き作成は現在版の不存在条件であって、削除markerがある、別権限で履歴を消せる場合までの保証ではない。registrarは履歴の厳密precheck/readback、単発試行、実SDK retry無効、別read-only reconciliationを守る。新規versioning/ライフサイクル/削除/別roleからの登録競合を制限するbucket policyと所有者readbackは実際の設置前に確認する。S3のIAM条件はPUT内容のSHAを承認済み値に固定する仕組みではない。exact byte/digest/VersionIdは信頼済みコードと後段deployレビューでも再照合し、登録済みだけで配置承認としない。
- ひとつのexact identity policyを別の承認者が版の置換/履歴管理で更新する設計候補。固定boundary/trustの変更、任意roleへのattach、任意資源操作は禁止。権限を切り替える承認者の狭いIAM権限と5 policy version上限、失効中の既存runner session、旧binding残存、実際のresource-policy経路を独立検証しなければならない。runner自身は変更や自己昇格できない。approval hashや合成scopeを本人認証と扱わない。ロール再作成・root反復・恒久権限が必要と断定せず、実際の制約が成立する方式を選ぶ。

検証：Python3.12.16、旧116＋新13＝129/129。合成scopeについて exact identity 5,132文字、fixed outer boundary 4,287文字、trust 516文字（compact、6144文字managed policy枠内）。同一pilotでGit/成果物digest変更時もouter/trust不変、exactのみ変化。過大な長いkeyで6,144超はfail closedし、無条件に緩めない。合成の小さなdeny評価器は外部AWS IAM Simulatorではない。版拘束/conditional put/他actions拒否/期限拒否の4負対照は失敗し、正確復元で129/129。実API/課金は無し。次はtrusted runnerの実行配置候補、exact bindingの別承認者、template版生成/読戻し、CFNの正規変更セット詳細adapter。現行の本人read-only preflight待ち、その他の実構築gateは維持。

公式参考：
- [CodePipeline action/resource](https://docs.aws.amazon.com/service-authorization/latest/reference/list_codepipeline.html)、[CodeBuild action/resource](https://docs.aws.amazon.com/service-authorization/latest/reference/list_codebuild.html)
- [S3 action/condition keys](https://docs.aws.amazon.com/service-authorization/latest/reference/list_s3.html)、[conditional writes](https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes-enforce.html)

## 9. code-only版のテンプレート登録候補

`native_release_template.py` は、前段の正式なZIP登録結果と独立Git照合済みのtemplate.jsonから、コードだけを更新するための固定テンプレート版を組み立てる候補。ZIP registrarのroleはJSON書込み不可であり、template登録は別承認/別限定role。CIロールからの書込み・同じroleの権限拡張は行わない。

1. 固定レビューとregistrarのreceiptを照合する（scope/pilot期限、Git SHA、review hash、release bucket/account、独立ZIP digest、exact VersionId、未配置状態）。既存版と同じcommitまたはZIP digestなら通常コード更新は作らず停止する。レビューのtemplate.json SHA-256を実byteと照合し、重複JSON key/非有限数値を拒否する。
2. 既存release bindingのexact template/version/ZIPを同一account、versioning Enabled、唯一履歴・VersionId指定・実byte/hashで読戻す。既存templateのbyteは同じ独立sourceを旧bindingで既存bootstrapと同じシリアライズしたものと完全一致する必要がある。旧版へのrollback用ZIPも再確認。新ZIPも独立digestのexact版で再確認する。構造の変更は別IaCレビューへ隔離し、この手順で置換しない。
3. 新bindingで既存renderer `bootstrap_policy.render_template` を使用。template全体を比較し、既存のArtifactKey/ArtifactVersionのAllowedValues以外は完全同一。両Parameter参照はDotFunction/BotFunctionのCode S3Key/S3ObjectVersionだけ、S3Bucket参照も正規形状。直接/別output/条件等の他箇所に参照が無いことを検査。変更後テンプレートが1 MiB以内、SHA256を確定し、JSON登録計画のhashにscope・前版・Git・ZIP/version・template digestを結合。
4. 独立した版登録承認を別途確認してから、同じ計画をreadbackし、exact digest.json keyに履歴/削除markerが一切無いときのみExpectedBucketOwner・IfNoneMatch:*・ChecksumSHA256付きで一回PUT。既存key/不明時には新規作成を繰返さず、別のread-only照合へ。結果のVersionId/Checksum、唯一履歴、同版の生byte/hash一致で `release_authority.binding` に対応する完全なcandidate release {git_commit,zip_sha256,zip_version,template_sha256,template_version} を返す。
5. 出力は登録済みのみ、`aws_action_authorized:false`。実CFN作成/実行、IAM・承認・rollbackは実施しない。実登録前に別template roleのimmutable ceiling・exact binding・期限・bucket policy・write retry無効・耐久一回台帳を確定し、正規変更セットadapterの全詳細と独立本人承認を分離して検証する。既存初回read-only preflightとbootstrap固定配布物は保持する。

検証：固定Gitの実template.jsonと合成旧新ZIP/S3で旧129＋新17=146/146。構造差分/独立source digest/新ZIP実byte hash/既存template key履歴の4負対照は期待どおり失敗、元byte復元146/146。旧ZIP、旧template、候補ZIPの版照合とJSONの一度の条件付き登録、成否不明/no retry、既存release binding形状を検証。実AWS API、リソース、料金はなし。次はCFNの実 `DescribeChangeSet` と既存 `release_handoff.exact_code_changes` を結ぶ正規readback adapterおよび別の承認境界、template専用限定roleとtrusted runner配置。実アプリが存在する、役割が移管済みであるとみなさない。

## 10. CloudFormationの正規変更セット読戻し候補

`native_release_changeset.py` は既存の `release_handoff.exact_code_changes` へ実AWS API形式の証拠を写す独立したread-onlyアダプタ。変更セットを作成するAPIも実行するAPIも呼ばない。実際のAWSで返るoptional値・mask・対象パス・型が未確認なため、安全に判断できない場合は停止し、実観測でアダプタを調整する。合成検査の合格を実サービスでの実行許可と扱わない。

1. 固定scope、旧版・新登録済み版の正規bindingと各ZIP/templateのS3 VersionId/bytes/digestを読み戻す。前段と同じテンプレート全構造比較（ArtifactKey/VersionのAllowedValuesだけ更新）および実binding値の照合。 `DescribeStacks` は同一stack ID/name、状態安定、既存role（初回移管と通常更新で区別）、Metadata/Ingress/Dispatchの3gateがNO、既存parameters/tagsを確認する。NoEchoの2subjectはmask値のみ、未知・無maskは停止。raw値をユーザー発話やログへ出さない。
2. 作成要求の純粋生成：ChangeSetType UPDATE、既定phase名・exact stack ARN、RoleARNはrotationのみ、TemplateURLは固定JSON VersionId付き、ArtifactKey/Versionだけ明示値、残りはUsePreviousValue:true、既存tags保持、通知先追加無し、nested/import無し、既定named IAM capabilityの明示（IAMの変更を許可する意味ではない）、一意ClientToken。実作成者の独立耐久journalに完全な要求と正規AWS応答のId/StackIdを固定し、承認境界を越えない。DescribeChangeSetがRoleARNや作成時のUsePreviousValueを全て返すと仮定しない。作成要求値/呼出し結果は独立実証が必要。このモジュールに渡すjournalを偽造して検証を通すことは禁止。
3. `ListChangeSets`, `DescribeChangeSet(IncludePropertyValues=True)` の全ページを限界付きで読取り、exact stack/name/IDに対する唯一の CREATE_COMPLETE/AVAILABLE、余分な別セット/未解決・nested/drift/rollback構造・通知先変更・capability/parameters/tagsの相違がないことを照合。実応答に応じた空値表現は不明を許容せず、オフライン候補では厳密に拒否する。 `GetTemplate` (Original/Processed) は旧stackと新change setで、該当JSONを既存版実byteから得た厳密構造と比較。非JSON/transform等の不明表現を勝手に評価しない。
4. 実resource変更は既存2関数のModify、Replacement=False、Scope Properties、正規PhysicalResourceIdのみ。 `Details` はStatic、RequiresRecreation=Never、Modify、Code全体又はCode/S3KeyとS3ObjectVersionの2つの明示詳細で、before/after値・causeと固定旧新版を照合。ResourceChangeのBeforeContext/AfterContext全文が正規JSONであり、CodeのS3値以外の構造が完全に等しいことを検査する。非Code変更、詳細欠落、値の曖昧化・truncation、置換/削除、Dynamic・driftは停止。正規化は既存handoffの2件Code schemaと照合する。
5. 観測途中にstack/changeset/テンプレートが変わっていないことを再読取り。分類だけでなくprivate raw change-detail/contextのhashを独立レビューhashへ含め、同じ分類でも異なる実値なら承認を流用しない。exact change set IDと独立承認済みreview hashの再読戻し照合を用意。ただしhash一致は所有者認証・実承認・実行許可そのものではない。返却は常に `aws_action_authorized:false`。実endpoint/dispatch閉鎖、sentinel保持、in-flight/unknownなし、初回権限停止・rotation role/immutable権限/rollback読取りの実観測、本人の独立承認と耐久的な一回実行記録は別の必須条件。次工程の実行アダプタがこれらを検証するまで勝手なExecuteChangeSetは行わない。初期閉鎖bootstrapは別件で本人のpreflight結果待ち。

検証：合成API（複数ページ、旧新実Git templateを使ったS3 fixture、変更2関数・before/after context）の旧146＋新23 =169/169。置換許容、非Code context差異見落とし、固定template readback省略、承認済みhashを照合しない4負対照で期待どおり失敗、元byte復元169/169。実AWS API/資源/料金は0。実行可能にするには別template role, trusted runner・実プロバイダ観測・権限とapproval経路・閉鎖/ロール移管の証拠をそろえる。先行の初回構築を通常CD実験に依存させない。

公式API:
- [DescribeChangeSet](https://docs.aws.amazon.com/AWSCloudFormation/latest/APIReference/API_DescribeChangeSet.html)、[GetTemplate](https://docs.aws.amazon.com/AWSCloudFormation/latest/APIReference/API_GetTemplate.html)
- [ResourceChange](https://docs.aws.amazon.com/AWSCloudFormation/latest/APIReference/API_ResourceChange.html)、[ResourceTargetDefinition](https://docs.aws.amazon.com/AWSCloudFormation/latest/APIReference/API_ResourceTargetDefinition.html)、[property-level changesの例](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-cfn-updating-stacks-changesets-samples.html)

## 11. template専用の準備・登録権限候補

利用者の普通のGit更新に手動ZIPを残さない一方、CI・ZIP登録・JSON登録・CFN操作を同一roleに集約しない。 `native_template_permissions.py` は先行template adapterの実必要操作だけを対象とする純粋なscope生成器。既存初回pilotのroleやZIP registrarには権限追加しない。

- 準備readerは、既存releaseから旧テンプレートとrollback ZIP、新登録ZIPの3キー・3 VersionIdだけをversioned GETする。S3のversioning状態と各exact prefixの版一覧の読取りは許可するが、未知の新テンプレートの読み書き、通常GetObject、別bucket、削除、CI起動、IAM、CFN、Lambda操作は拒否する。
- 独立Git source bytes/レビューsha、旧templateの再生成digest、新候補の全構造比較と同じ計画の再生成をscope生成時にも検査する。正規S3で先行 `template.prepare` を実施・旧版/新ZIPを読戻した計画の全フィールドとcanonical hash、別の承認hashが一致する場合のみwriterの候補を生成する。hashは利用者の認証や承認そのものではない。readerとwriterはそれぞれ別の固定role/runner/trust、自己昇格・相互AssumeRoleなし。新テンプレートに実作成前VersionIdは無いので、そのexact digest.jsonキーのversioned GET/readbackだけ許す。旧3キーの版指定は不変。
- writerだけ、新しいexact JSON keyにIf-None-Match:*付きPUTを許す。CopyObject由来指定、ZIP書込み、旧JSON書込み、別key、通常GetObject、null版を明示拒否。既存adapterは履歴不存在、byte checksum、ExpectedBucketOwner、正規VersionIdとreadbackを要求する。外側の固定境界は専用bucketの64文字digest様.zip/.json読み取りとwriterの.json書込みだけ、IAM globが16進文字を検証しない部分はexact境界で絞る。両境界に東京・TLS・同一owner・期限・制限外action/resourceの明示denyを持たせ、固定pilot最大7日・個別窓最大900秒に限定する。
- compact IAM managed policy文字数合成例 reader exact 3,699 / outer 2,540、writer exact 5,010 / outer 3,484、trust各533。6,144超はfail closed。実AWSのpolicy contextやresource policyによる別経路・古いsessionが新bindingを使えないこと・5 policy version上限、削除marker/競合・未解決operationの扱いを実構築前に確認する。固定runnerはcandidate source/ZIPから実行コードを選ばず、信頼済み別配布、独立承認者による短期bindingとsingle-attempt ledgerが必要。IAMでPUT内容の正しいhashそのものを保証できないことは先行registrarと同じ。readbackで不一致なら配置禁止。
- 次に実行権限を持たないread-only closed state observerと、初回旧role停止/rotation/無変更復旧用の証拠を具体化する。正規provider応答、閉鎖sentinel/無処理、過去版rollback・独立承認IDと実行one-shot境界を分離して扱う。本候補はAWS資源作成・設定・課金・認可や実運用開始ではない。

検証：Python3.12.16、旧169＋新11=180/180。合成S3を実adapterの呼出し全件で両policiesの局所評価器に通し、reader/別writerの1回登録と読戻しに過不足が無いことを確認。余分なgrantが存在する合成負対照でも別key/owner/time/region/null版/他操作拒否、計画hashとexactキー/旧版/別trustを検査。版指定、外側ZIP書込み拒否、条件付きPUT、承認hash照合の4負対照は失敗し、元byte復元後180/180。局所評価器はAWS IAM Simulatorそのものではなく、実IAM評価と実resource policy検査・実runner/ledgerは未実施。初回read-only preflightは別工程として維持。

公式仕様：[S3 authorization](https://docs.aws.amazon.com/service-authorization/latest/reference/list_s3.html)、[S3 conditional writes](https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes-enforce.html)、[ListObjectVersions](https://docs.aws.amazon.com/AmazonS3/latest/API/API_ListObjectVersions.html)、[GetObject](https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObject.html)。

## 12. 実閉鎖・永久sentinelのread-only observer候補

`native_runtime_closure.py` は先行changeset審査とは独立に、対象stackの同一ID・確定role・3閉鎖パラメータ・PilotApproved=YES、実固定artifact digestとLambda設定、専用HTTP APIの実物を照合する。専用APIのexecute-api endpointがdisabled、route/integration/stage/authorizerが全頁で空でなければ停止する。公開URLへの試験リクエストや新規route作成はしない。両Lambdaのexact ARN/role/実CodeSha256/状態/timeout/閉鎖環境変数、追加alias・published version・function URL・event source mapping・event invoke config無し、GetPolicyの明示ResourceNotFound 404（関数本体の同一性を前後で読む）、reserved concurrency 0又は1を照合。全構造と台帳を二回読戻し、変化や不完全なページは拒否。環境変数の非必要な値、JWT subject、外部URL、秘密、台帳本文を結果やエラーに含めない。

DynamoDB専用tableのARN/name/ACTIVE/table ID/複製・余分な索引なし、削除保護、TTL disabled、key schemaを照合し、同一feedの request/result/outbox 3行のみ一回のTransactGetItemsで整合読取り。期限切れrequestを消失と見なさず、正規digest・対応receiptの同じwriter式・result/outbox完全一致を検証。未使用／完了／dispatch unknown／accepted incompleteを区別し、原本の移動・再送・復元・削除は行わない。別途、過去の独立したprivate witness（table ID・行のcanonical digest・状態）と比較し、一致してかつ未使用または完了だけをsentinel保持の候補とする。候補の現読取りから過去witnessを捏造しない。未知dispatchが有効期限を過ぎても完了としない。

**閉鎖と無処理の分離**：構造が閉鎖でも、同一アカウントのidentity policyから直接Invokeできる主体、既に開始した実行、既存非同期キューはそれだけでは排除できない。reserved concurrency=0も新規稼働の抑止の観測で、実行中・非同期キュー空の証明としない。CloudWatch集計値の欠損も0ではない。初回固定構成はLambda timeout 15秒、concurrency 1を維持し、本observerは設定writeをせず、no_inflight/no_unknown_operations/sentinel_preserved（過去witness未照合時）をnullのまま返す。今後の独立gateでは正規の排他操作記録、実invoke許可凍結と適用時刻、同期実行のdrain、非同期enqueueの有無と照合、未知操作/dispatchの解消、旧operator/role書込権限の失効、既存初回stack roleと限定rotation roleの移管証拠を具体化する。Lambda標準非同期保持は最大6時間のため、15秒待機だけを一律に無処理証明としない。このobserverだけで先行handoffのboolを埋めたりExecuteChangeSetを行ったりすることは禁止。実AWS利用・資源・設定・費用・承認なし。

正規仕様：[API Gateway Routes](https://docs.aws.amazon.com/apigatewayv2/latest/api-reference/apis-apiid-routes.html)、[Lambda GetFunctionConfiguration](https://docs.aws.amazon.com/lambda/latest/api/API_GetFunctionConfiguration.html)、[GetPolicy](https://docs.aws.amazon.com/lambda/latest/api/API_GetPolicy.html)、[ListEventSourceMappings](https://docs.aws.amazon.com/lambda/latest/api/API_ListEventSourceMappings.html)、[ListFunctionUrlConfigs](https://docs.aws.amazon.com/lambda/latest/api/API_ListFunctionUrlConfigs.html)、[非同期キューと失敗](https://docs.aws.amazon.com/lambda/latest/dg/invocation-async-error-handling.html)、[Lambda concurrency](https://docs.aws.amazon.com/lambda/latest/dg/configuration-concurrency.html)、[DynamoDB TransactGetItems](https://docs.aws.amazon.com/amazondynamodb/latest/APIReference/API_TransactGetItems.html)、[DynamoDB transaction isolation](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis.html)。

Python3.12.16、旧180＋新18=198/198。全頁無視、dispatch flag省略、過去witness不一致許容、unknown/incomplete受入の4負対照はいずれも対応する検査で失敗、その後元byte相当を復元し198/198。正規Git固定templateを使う合成APIのみ。実応答のshape・専用observer IAM権限・実排他動作は未実証。実際の初期基盤PASS・artifact登録の本人確認は独立して進める。

## 13. 実閉鎖observerの限定読取り権限候補

`native_runtime_permissions.py` は同一pilot account・固定stack・region・7日設定の内側、独立した最大900秒の実観測窓を生成する。正規のstack physical ARNだけの DescribeStacks、固定HTTP API本体と4つのcollection ARNだけの apigateway:GET、2関数の GetFunctionConfiguration/GetFunctionConcurrency/GetPolicy/ListAliases/ListVersionsByFunction/ListFunctionUrlConfigs/ListFunctionEventInvokeConfigs、専用tableのDescribeTable/DescribeTimeToLive、DynamoDBのGetItem（実際はTransactGetItemsの認可）だけを許す。DynamoDBでは正規 `dynamodb:LeadingKeys` の同一feedと `dynamodb:EnclosingOperation=TransactGetItems` を全値一致・Null拒否・誤値明示Denyで固定する。IAMではsort keyを指定できないため、実adapterが固定3キーしか要求しないことと信頼済みrunnerを別に検証。通常GetItem、他feed/他table、Scan、秘密の取得、Lambdaコードダウンロード、Invoke・CFN実行・IAM変更・一切のwriteを禁止。明示Denyを含む固定outer boundaryと、exact stack ID・時刻の狭いidentity policyを分離する。TLS、region、CurrentTimeの欠損/違反も拒否する。

`lambda:ListEventSourceMappings` は公式Service Authorization Referenceでresource type/condition keyが空欄のList action。FunctionNameでAPI応答を絞れても、IAMがそのfilterを強制するとはいえない。exact observerの権限には**含めない**。この1 actionだけ（Resource=*、東京、最大900秒、独立runner）のoptional inventory候補を別に生成可能とし、アカウント内のmapping metadataを列挙できる残余範囲を明示。利用者の別途承認か、本人/独立observerにより対象2関数だけの実filter readbackを証拠として受領する方式を選ぶ。実adapterは別clientを必須とし、同じclientなら停止。固定したARNのFunctionName filterで全ページを読み、不正・余分なmappingがあれば閉鎖判定を拒否。オブジェクトが別というだけでは実credentials・runnerが別である証明にはならず、正式な実role identity/provenanceとIAM検査は残る。新規grant/料金/実AWS呼出しはない。

公式資料：[Lambda Service Authorization Reference](https://docs.aws.amazon.com/service-authorization/latest/reference/list_lambda.html)、[API Gateway V2 Service Authorization Reference](https://docs.aws.amazon.com/service-authorization/latest/reference/list_apigatewayv2.html)、[DynamoDB transactions IAM](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis-iam.html)、[DynamoDB fine-grained access](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/specifying-conditions.html)。

Python3.12.16、旧198＋新10=208/208。別roleにしかないList権限、他stack/API/table/functionのDeny、transaction/partition整合、時刻/region/TLS、別clientの境界、および実adapterの合成全呼出しを同じ狭い評価器に通す。action allowlist消去、他resource拒否消去、誤partition拒否消去、同じclientの受入の4負対照で期待どおり検査失敗、復元後208/208。AWS IAMの実シミュレーションではなく実role設定とresource policyによる別経路の検証は未実施。今後はno_inflight、旧権限凍結とrotation、operatorの排他一回実行の実証を別gateにする。初回の成果物登録・閉鎖基盤とは独立。
