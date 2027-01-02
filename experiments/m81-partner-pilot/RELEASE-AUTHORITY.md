# AssistantBridge の版更新権限（検討案、未実装）

2027-01-02、本体のAWS資源操作をGit上でバージョン管理し、初回後はrootからの通常操作を避けたい要件を整理した。正式に権限を付与したものではない。現在の [固定一版pilot](IAC-OPERATIONS.md) のコード・期限・承認・SSP/Dropboxの分界は変更しない。

## 選択と前提

固定一版pilotの既存手順は、7日間にinitial/metadata/ingress/dispatch/closeを同一テンプレート版で行い、停止・片付けまでadminで実施するためのもの。異なるGit版へ移行する機能ではない。新しい版が必要になるたびにroot権限でbootstrapを再実施することを通常運用にしないため、将来のリリース権限は別責務として設計する。実リソースの作成・更新の承認とは別。期間7日/cleanup24hを超える恒久運用・課金の新規承認はまだない。

方式比較:
- 一版固定の既存方式：権限が確定版だけに厳密、既にオフライン59件検査。初回pilot向け。異版デプロイは拒否。
- 管理者に任意IAM権限またはAdministratorAccessを与える方式：便利だが他資源・自己権限変更も可能となり、今回の対象と分離できない。採用しない。
- 専用release-approval/operation分離：rootが初回だけimmutableな外側境界とMFA trustを作り、承認済み特定版のバインディングを変更する限定roleを設置する候補。複数版管理ではこれを推奨。現行role付与方法をそのまま広げず、新しい権限構成は独立の検証候補とする。初回の用意をまとめれば同一の有効期間・専用環境内の通常版更新ではrootを不要にできる。アカウント全体の恒久管理とは別。

## 責務と権限境界

以下は候補の論理名。実AWS名・物理ID・端末・実資格は未作成、実環境で権限評価が必要。

| 主体 | 本来行うこと | 禁止すべきこと |
| --- | --- | --- |
| root / 所有者 | 初回限定で閉鎖API/S3/Cognito等の物理ID、immutable boundary、専用roles/trust/期限、adminへの限定AssumeRoleだけを確定 | 通常リリース、SSP経由の秘密請求、恒久的な広範admin権限 |
| admin / release-approver（独立MFA role） | 同じ専用S3への承認済み成果物登録、exact VersionId/hashの読戻し、版バインディング用の固定policyだけを新versionへ切り替える | provider自身のboundary/trust/権限変更、任意IAM・自己昇格、stack実行・Webhook発火、他のresource policy・既存資源への変更 |
| admin / operator（独立MFA role） | 承認済みexact template/version/stack/role/change-set名で差分確認、承認済み適用・読戻し・停止・期限付き片付け | 任意policy更新、バインディング変更、自分への付与、別stack/別role、直接リソース変更の増設 |
| CFN service role | immutable境界内の当該専用stack、事前発行済みAPI ID、対応するruntime role境界などの資源操作 | 境界・自己policy/trust変更、approval role操作、他資源や資格へのアクセス |
| Dot/Bot runtime | 既存のrole別ツールと限定台帳・専用secretを扱う | リリース、IAM、他role/他feed、任意の外部送信 |

外側の不変境界はrootだけが管理する。adminの既存MFA/アカウント管理権限を上書きせず、専用roleへのAssumeRoleにexact principal/MFAを設定し実短期sessionで条件を検証する。期限付与/失効、希望する利用期間/費用を独立に承認する。

**注意:** IAM CreatePolicyVersionはpolicyの本文を審査する機能ではなく、既定版へ切替もできる。単にpolicy ARNを限定しても「そのpolicyにどんな権限を書けるか」を拘束できない。同じ信頼された本人がrelease-approverを使う場合でも、そのrole自身およびoperator/CFN/runtimeには別のimmutableな外側境界と必要な明示Denyを設ける。どのresource-based policyが別途許可を与えられるか（session ARN、wildcard principal等）もIAM境界だけで遮断できると考えず、専用S3/SSM/Lambda等のresource policy変更の経路を明確に制約・検証する。approvalポリシー版の変更先は、operator/CFNに既に付与された版バインディング専用policyのexact ARNのみ。自身/role trust/境界policyのCreatePolicyVersion・SetDefaultPolicyVersion・DeletePolicyVersion、付与/削除/移管、その他IAM変更は許可しない。任意policy JSONの生成・ユーザー側のレビュー回避は不可。境界の安全性が証明できない場合はrelease機能を付与せず、一版固定pilotを使う。

CFN service roleはstackに付くと通常は解除できず、そのstackを操作できる別主体も利用し得るため、PassRoleの限定だけでなくstack操作の主体・資源も限定する。現行のroot先行API ID、境界付きruntime roleを維持。新規のサービス・リソース種類や専用境界の拡大は、通常の版更新ではなく別設計と明示承認にする。自動承認・任意テンプレート・任意Git SHAからのデプロイは禁止。

## 同じ専用環境に新Git版を登録する手順案

1. Gitのreviewed commitを固定し、既存との差分、必要なリソース・権限、期限・費用・安全性をレビュー。独立一時環境でオフライン検査と東京CFN lint、依存固定・成果物再現・SHA256検証。resource type/role/物理ID/外側境界が変わるなら通常リリースでは扱わない。
2. 旧版のendpoint/dispatchを先に閉鎖し、ID/タグ/停止のreadback。既存sentinel/台帳/結果の保持、in-flight処理の観測を行う。既存の合成1件上限、期限、再送禁止を変更しない。旧版の未確定変更セットや実行中操作があれば中断し確認。release-approverとoperatorの操作を同時に行わない。
3. MFA release-approverで専用版領域に新しいdigest名のartifactと物理リソースを拘束したtemplateを登録（create-only、versioning、checksum/VersionId読み戻し）。元Gitのhash、生成後hash、S3 exact VersionId、期限、role、変更セット名をprivate bindingへ記録。実情報・秘密はGitへ載せない。
4. 固定上限境界以内に限定した次のバインディングpolicyをコードから生成し、diff/Access Analyzer検査と人のレビューを経る。旧版の必要なreadback/ロールバック範囲だけを保持し、余分な版へのアクセスを許さない。非既定版を作成・全文照合した後の切替をreviewed scopeでのみ行う。部分切替ではoperatorを扱わせない（閉鎖を保持し適用grantが同じreleaseを指すことをpreflightで検査）。IAM最大5版、既定版や必要な旧版を盲目的に削除しない。成否不明なら観測のみ。
5. MFA operatorの新しい短期sessionで exact release binding/権限・対象stack/role・現在endpoint閉鎖を読戻し。変更セットで差分/置換/削除を確認、承認された段階だけ実行→stack完了→exactリソース読戻し。失敗/unknown→閉鎖維持、観測のみ。必要なrollback権限を事前に安全範囲内で設計し、成功・承認なしに旧版へ再適用したり発火しない。
6. 元のGit SHA、template/ZIP hash、release phase/変更セットの証拠digest、承認/実行/readback/結果・rollbackの状態を [Gitの非秘密記録](IAC-OPERATIONS.md) へ記録。実ARN/VersionId/roleや変更セットIDはprivate ledgerで相関。新旧bindingのreadback後に不要な版権限を失効、旧版資産の保持期限に従う。
7. 停止/廃止は既存の閉鎖→資格失効→stack→exact残資源→artifact exact版→role/boundary/grantの順。専用release roleの失効/削除も既存汎用adminや他資源を巻き込まない。操作者が自己権限を変更できる権限は設けない。片付けのための専用委譲を上記条件で別に検証する。

## 実装や構築の前の検査計画

- 既存一版pilotに変更を混ぜない。純粋policy生成器/CFN差分/役割ごとのIAM権限テストを別の固定候補で追加。Access Analyzer ValidatePolicyは必要だが、評価される実権限の保証ではない。実MFA/STS role trust、正規AWSのpolicy simulatorと最小の実環境readback/action gateで確認する。リリース用追加権限はオフラインでも全scopeの負の対照を通してから提案。
- 旧・新VersionIdの混同、他stack/role/region、外部bucket、任意変更セット名、未承認テンプレート、自己/境界/他policy更新、resource-policyによる越境、TTL/expiry後の作成、旧Webhook再発火、二重update・credential不明、失敗後replay、5版上限とcleanupを拒否/観測のみとするテスト。
- 認証・費用・期限・外部サービス・SSP/新聞との分界は固定一版pilotと同じ厳格な条件。追加role等に実請求・権限の影響があれば別に確認。現時点でIAM JSON変更、AWS資源作成、release実行、ユーザー端末変更は行っていない。

公式一次資料: [IAM管理ポリシーの版管理](https://docs.aws.amazon.com/IAM/latest/UserGuide/access_policies_managed-versioning.html)、[Permissions boundaries](https://docs.aws.amazon.com/IAM/latest/UserGuide/access_policies_boundaries.html)、[IAM policy評価](https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_policies_evaluation-logic_policy-eval-denyallow.html)、[CFN service role](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-iam-servicerole.html)、[CFN変更セット](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-cfn-updating-stacks-changesets.html)。

## オフライン検証候補：版バインディングと承認者上限

独立検証枝 `verification/M81-release-authority` の `release_authority.py` は既存一版pilotのbootstrapを変更せず、専用scope・旧版・候補版・読戻し観測の厳密schemaからレビュー用の二つの版バインディングpolicyと承認者の不変上限候補を生成する。実AWS API、CLI、資格やネットワークを使用しない。実行入力は秘密ではないが個別の物理ID/VersionIdを含むためGitへの登録対象外。テストは全て合成値。

- Git commit、ZIP/テンプレートのdigest/VersionId、scopeとreleaseの相関digest、固定期限、唯一の専用bucket/stack/CFN role、版固有の有限変更セット名を生成。旧版と候補版の混同、同一digestの不整合、期限外、不明な読戻し、未閉鎖、処理中、sentinelの不明、既定版の差異、IAM既存5版時は計画生成を拒否する。自動削除・rollback・適用なし。
- 承認者は二つの専用policy ARNへの版作成/切替と読取り、同一所有者の専用S3領域への条件付き新規登録・版読取りだけの候補。MFAなし/時刻不明/期限外、他policy・他bucket/所有者、任意IAM・stack実行・resource-policy更新・旧版削除を明示Denyする。対象bucket/roleや固定policyへの実付与はしない。S3 prefixはdigestの暗号学的検証ではなく外側制約、実byte/VersionId確認は別責務。
- 版登録前後の観測値は今後の正規AWS取得のschemaであり、合成boolや関数の出力だけで承認・読戻し・安全性を保証しない。`CreatePolicyVersion` が作る文書はIAM自体では検査できず、`ExecuteChangeSet` の版固有名も厳密な実ID確認を代替しない。実機能を有効化できる状態ではない。
- 次の独立工程：operatorとCFNのimmutable ceiling、resource-policy経由の明示Deny、実bucketのversioning/owner/public access/条件付書込み、role trust/MFA/期限の検査を具体化し、閉鎖時に全てのbindingをreadback、変更セットのnameとexact IDを確認する。既存policyとの重複除去と、別途限定したcleanup/失効/旧版保持も必要。予約済み1件sentinel・既定の7日/cleanup24h・費用条件は不変。実AWSで検証する前に旧bootstrapを実行しない。

検査：Python 3.12.16、合成17/17、既存bootstrap模擬20/20 合計37/37、他policyの明示Deny除去・exact ZIP VersionId条件除去・5版停止除去を各負対照として実際にテスト失敗、元ファイルの実byte復旧後17/17。ローカルmatcherはこの生成式の限定的なfixture検査でAWS IAMの評価器ではない。既存の製品59/59全体や実CFN lintは今回再実行せず（旧版のtemplate/code/配布物不変）。AWS実資源、権限付与、実アカウント、費用、公開、Webhook、本人PC、mainは未変更。

公式参照：[S3条件付き書込み](https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes-enforce.html)、[CloudFormation Action/Resource/Condition](https://docs.aws.amazon.com/service-authorization/latest/reference/list_cloudformation.html)、[S3 Action/Resource/Condition](https://docs.aws.amazon.com/service-authorization/latest/reference/list_s3.html)。

## 不変上限の容量・通常版更新の分割候補

既存一版pilotのCFN用3policyを単一文書にまとめると、合成scopeで11,336文字・51 action。action/resourceの明示Denyだけを圧縮した上限試案も6,749文字でIAMの6,144文字上限を超える（これはその組合せの実測であり、あらゆる最適化が不可能との意味ではない）。またLambdaのAddPermissionにはService Authorization Reference上の`lambda:Principal`はあるが、渡すAPIのSourceArnを拘束する専用condition keyは見当たらない。単に`apigateway.amazonaws.com`を固定しても対象APIの物理IDまで制限できない。既存初回構成・phase・cleanupに必要な権限を、版更新権限と同じ可変policyの下に置かない方向を検討する。

独立の`release_ceiling.py`はコード差替え限定の候補を生成する。operatorは専用stack/role限定の変更セット、専用template名前空間・MFA・期限・東京・S3所有者を上限で制約する。CFNは既存2つのLambdaの読取り・UpdateFunctionCodeと専用S3の版読取りだけに限定し、IAM role/PassRole/権限変更、Lambda resource policy追加・削除、API変更、その他資源変更・削除を明示Denyする。operator 5,717文字、CFN 2,491文字、既存scopeの長い識別子の対照も5,841/2,599で上限内。実サービスの許可判定ではない。

Gitの固定source templateの形状をrenderした旧/新両版と照合し、両方の実byte SHA256、ZIP key/VersionId、固定scopeを検証。template上の通常の差異は既存のArtifactKey/ArtifactVersionの拘束値だけ。IAMRole・Lambda Permission・ApiStage・function設定・条件・gate等を変更した候補はこの経路では拒否。外側の専用URL/phase名前空間を許しただけでは、旧版や別の許可文書を拒否できないことを独立対照で実証したので、第一単位のexact version identity policyと実変更セットIDの照合は必須。承認者が悪意あるコードを登録してもコード内容自体をIAMが保証することはない。実行を許可する前のレビュー、固定成果物実byteの照合、専用runtime境界とリソースポリシー拘束が不可欠。

これは一版pilotも、構造変更を伴うIaC管理も取り消さない。次の検討は初回のroot固定構築・resource policy/IAMを作る閉鎖役割、通常版更新専用role、停止/cleanup roleの分離。固定初回stackのCFN service roleの移行、ロールの実付与・失効条件、CloudFormationが変更しない資源にも要求する読取り、実AWSのexact condition key提供、source ARN・resource policy・runtime動作と許可の境界、既存phase/停止/7日+24h条件を実証する。作成・更新・削除の関係が確定していないため、現在のcode-only候補をそのまま配置しない。

検査: Python3.12.16、追加10/10、第一単位17/17＋既存bootstrap20/20計47/47。scope外actionの明示Deny、固定CFN roleの明示Deny、template完全形状照合を各除去して負対照で失敗、元byte復元後47/47。AWS実IAM評価・実リソース・実権限・公開・課金・PC操作は未実施、main/製品作業枝は維持。実行可否は`aws_action_authorized:false`。公式参照：[IAMサイズ上限](https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_iam-quotas.html)、[Lambda action/condition keys](https://docs.aws.amazon.com/service-authorization/latest/reference/list_lambda.html)、[IAM action/conditions](https://docs.aws.amazon.com/service-authorization/latest/reference/list_iam.html)。

## 操作単位とGit管理（2027-01-02 11:28 JST 本人方針）

初期構築を無理に一操作へ詰め込む必要はないとの本人確認を受領。従来の「root一回」記載は通常運用でrootを多用しないための設計目標であり、必須の操作回数ではない。初期基盤、immutable境界・role/委譲設定、閉鎖状態での構築、版登録、変更セット確認・適用、インフラ変更、閉鎖・片付けはそれぞれ独立したGit管理の手順と実結果の判定を持たせてよい。各段階の正規読戻しと責務・権限分離を優先し、rootに戻る回数を減らすための権限拡大や同時実行は不要。必要なときだけ明示承認の上で限定的なowner操作を行える。AWS実資源はまだ作成せず、固定一版pilotの旧実行案も保留する。

## 分割した構築・版更新の入口とservice roleの移管（検証第三単位）

本人の一操作に集約しない方針に従い、既存一版pilotを維持しながら通常版更新は異なるrole/作業境界にする。AWSのサービスroleはstackから除去できないが、変更セット/stack更新時に新roleを指定すると以降のstack操作で使われる。`iam:PassRole`だけを制限しても、旧roleがstackに関連付いている間の他のstack権限を持つ主体は旧roleを利用し得る。初回の構築権限をそのまま通常更新へ流用しない。各段階は独立のGit管理された資料・スクリプト・明示承認・読戻しで閉じ、前回未確定時は観測だけとする。

| 工程 | 対象と完了境界 |
| --- | --- |
| 前提確認 | Git固定版/実byte/hash・東京枠・MFA/費用/期限・既存衝突確認 |
| 閉鎖基盤 | 専用API物理ID、閉鎖Cognito選択、専用bucketの所有/region/公開block/versioningを読戻し。初回で複数の限定owner操作になってもよい |
| 成果物登録 | exact ZIP/テンプレートのVersionId/hashと物理IDを私的bindingに記録 |
| 権限委譲 | 固定role/境界と有限MFA主体、定義・trust・添付を別途読戻し。既存root一版手順は保持 |
| 初回閉鎖アプリ | 固定一版の専用stack/RoleARN/runtime境界を構築し、まだmetadata/ingress/dispatchは開かない。既存の段階試験は個別に明示判断 |
| 通常版更新準備 | 閉鎖・sentinel保持・未確定操作無し・旧広い初回権限の停止、同一stackの限定rotation roleを個別に確定 |
| 通常コード版更新 | exact変更セットIDと新role/template、既存2 Lambda Codeのみの差分、置換無しを確認。元role/権限失効・実適用版を読戻す |
| IaC構造変更 | このcode-only権限で扱わない。実diff・影響・必要権限を別のGit版と変更セットに記録し個別に検証・承認する |
| 閉鎖・片付け | 停止/資格・専用資源・exact artifact・権限を分け、削除は別の限定role/明示承認を検証。閉鎖後の自動再開なし |

### 通常版更新専用roleと旧版読取り

`release_authority.py` と `release_ceiling.py` の通常更新候補は初回の `...-deployment` ではなく別の `...-deployment-rotation` ARNを生成する。可変policyは通常の`...-code`変更セット名一つだけに結びつけ、初回のinitial/metadata/ingress/dispatch/close権限を一緒に持たせない。新role境界の合成サイズはoperator 5,777文字、CFN 2,491、長い識別子の対照5,901/2,599。実AWSでのPassRoleやservice role移管は未検証。

更新中にCloudFormation自身が失敗時のrollbackを行う可能性がある。これまでの「新版だけのartifact読取り」では旧ZIP等を必要としたとき復旧不能になり得る。候補版移行中はCFN側だけ、正規に事前確認された旧ZIP/テンプレートのexact VersionId読取りを別Sidで保持する（同一物は重複しない）。operator側の旧版変更セット作成/実行は許さず、手動再適用やdispatch再発火も禁止。閉鎖のまま適用完了・新RoleARN・新版artifact・旧権限失効を確認後、別の版policyへsettleして旧読取りを失効させる。CFN policyに必要となる版作成枠はtransition+settleの2つ、operatorは1つ。既定/必要旧版の削除やロールバックを自動化しない。実環境でCloudFormationが実際に要求する権限と既存readback経路は別検証する。

### 純粋な移管前後の照合

`release_handoff.py` は正規観測予定の閉じたschemaについて、旧role・同一stack ARN/ID、新roleのtrust/boundary、旧operator grantsの取消と旧role書込権限の凍結、閉鎖/未確定操作無し/台帳sentinel保持、旧新版相関、exact作成時role/templateと変更セット名/ID、2件のLambda Code Modifyのみ（Replacement=False、詳細完全）、新roleへの実適用読戻しと閉鎖継続を検証する。`DescribeChangeSet`が作成時のRoleARNを返すと仮定せず、作成時の確定済み要求記録と適用後のstack RoleARNの別の読戻しを要する。実APIの結果をこの正規化schemaへ写すadapterは未実装で、boolを自作して完了扱いにしてはならない。未確定・rollback状態・別role／別差分はsettle不可。この関数はどのstageでも `aws_action_authorized:false` を返す。cleanupやインフラ変更を自動化しない。

検証：Python3.12.16、既存一版bootstrap20＋版登録19＋不変境界10＋移管6＝55/55。別rotation roleの除去、旧provider読取りを失う変更、CFN2版枠の緩和、旧role凍結未確認の受入、Lambda置換許容の5負対照は各失敗、実byte復元後55/55。既存固定一版pilotのtemplate/コード/配布物・main無変更。実AWS、実ARN/権限付与、実作成、課金、本人PC操作は無し。

次は分割された初回構築・権限委譲の実際のスクリプト境界/既存の耐久journal・観測と失敗の復旧を、固定一版と矛盾しない形で具体化する。通常版の実動採用より先に既存の閉鎖一版試験の実行手順を明確にし、別工程のために無意味に初回試験を遅らせない。ただし現時点で旧bootstrapの実行保留は変更しない。実際に作る段階は本人の承認と具体的な固定資料を別に案内する。

公式参照：[CloudFormation service role](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-iam-servicerole.html)、[CreateChangeSet](https://docs.aws.amazon.com/AWSCloudFormation/latest/APIReference/API_CreateChangeSet.html)、[ContinueUpdateRollback](https://docs.aws.amazon.com/AWSCloudFormation/latest/APIReference/API_ContinueUpdateRollback.html)。

## 初回の直接連携を先に進める独立手順候補

本人の分割方針に対応し、[BOOTSTRAP-STAGED.md](BOOTSTRAP-STAGED.md) に固定一版pilotの初期基盤・artifact登録・IAM付与を独立CLIに整理した。S3 versioning初回設定後は公式推奨の15分待ちを別stageへ切り離し、物理基盤の作成成功と版登録を混同しない。[S3 Versioning](https://docs.aws.amazon.com/AmazonS3/latest/userguide/versioning-workflows.html)。異なるstageのwriteを自動連続実行せず、私的journalとcreate-only attempted/verified・実閉鎖/ownership/VersionIdのreadback、不明時の停止を共通化。初回の既存CFN/template/ZIP/限定権限は維持。版移管の候補は独立検証のまま、初回通信を待たせるために必要な工程とはしない。実機能・AWS実作成の承認はこれとは独立。
