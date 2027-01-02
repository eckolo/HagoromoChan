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
