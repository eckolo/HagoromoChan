# M81 第1フェーズ：AssistantBridge 専用AWS運用

実AWSの名前は機能名 `assistant-bridge`。M81は開発管理名のみ。既存16/33/39件等の試験履歴はGitに保持。今回の方針は [本人手渡し手順](BOOTSTRAP-HANDOFF.md) が正本（旧版のtemplate-body、API本体のCFN作成、一方向新聞、PC直公開、Events/scheduleの案は今回使わない）。

- root：本人の明示作成条件・費用・期限・OAuth選択成立後にだけ、一度のbootstrapで閉鎖APIを事前作成してexact IDを取得。版固定の専用S3 staging、role境界2つ、専用CFN service role、既存adminの有限MFA限定pilot grantを作成。先行Cognitoは本人選択時だけ未公開状態。既存adminや無関係資源を変更しない。作成は現在未実施。
- CFN service role：専用stackのみに使い、runtime role作成とinline policy設定はroot作成の対応する固定permissions boundaryが必須。境界の削除/付替え/版更新、trust変更、任意role作成、operator自己変更は不可。API childは事前発行済の物理IDだけに限定。V2 childタグ継承を仮定しない。rootが版固定template/ZIPをS3 staging、CFN operatorの変更セットはexact TemplateURL・CFN role・stack ARN・finite phase名前だけ。AWS権限・dependent actions・MFA条件は実環境で検証後、拒否時は緩めず停止。
- admin：正式OAuth設定、初期閉鎖CFN、metadata、JWT data ingress、dispatchの各承認gateを担当。JWT署名とissuer/aud/sub/scope/expは前提、書込のユーザー承認を回避しない。AppのAWSアクセスキーは発行しない。Webhook秘密はDot専用のStandard SecureStringにのみ本人が設定・Bot明示Deny。
- 片付け：先にendpoint disabled、routine停止、資格失効、stack→exact API→必要な専用pool/secret→S3 exact版→CFN専用role/境界を消去、owner adminからpilot grantだけdetach。試験期限＋24hの削除猶予、作成は期限内。自己権限の任意変更を防ぐため最後に権限を外す。無関係なadmin本体/MFA/preflightを消さない。途中失敗は閉鎖状態・残実資源を観測、再発火/作成再試行をしない。詳細なroot/CloudShellコマンド、Cognitoの正式判断、費用見積、公式参照は [本人手渡し手順](BOOTSTRAP-HANDOFF.md)。

今回の合成検査は実AWS/JWT署名/IAM評価/Access Analyzer、正式ユーザー/書込承認/外部Webhookを実測していない。M81全体完了ではない。

## Git を正本とする構築・更新・廃止（2027-01-02 の運用案）

目的はリソース定義と操作手順を再現・差分レビュー可能な版として管理すること。配布ZIPの有無を目的にしない。SAM、CDK、Terraformへの置換は現時点では不要。CFNはSAMの基盤であり、既に検証した通常のリソース、JWT付きHTTP API、固定S3 VersionIdとphase別の制約をそのまま利用できる。SAMの自動生成リソースやCDKの追加bootstrap、Terraformの別state/lock管理を現行の限定pilotへ持ち込むと、再検証と権限変更が増える。

### 1. Gitで管理するものと実環境情報の分離

- ソース版: `template.json`、`iam-boundaries.json`、`bootstrap_policy.py`、`bootstrap_owner.py`、`prepare_operator.py`、`package_candidate.py`、`requirements.txt`、検査、README、運用手順、承認段階。初回は固定commit `b2ed9e5608ddb2f42cd5eb3231ea7c9c49b9f21d` の検証対象を用いる。現在の方式はCFNだけで全資源を宣言するものではない。閉鎖API/S3/Cognito・IAMのroot側bootstrapはGit管理の手続き型コードで作り、物理ID確認後に限定CFN権限を作る。固定版から非秘密のテンプレート・role/phaseパラメータを生成する手順も版管理する。
- 生成物: ダウンロードしたPython依存は固定版・wheel RECORD hash照合、`package_candidate.py` で時刻/順序を固定したLambda ZIPを生成する。Gitに巨大なZIPをコミットしない。出力digestがレビュー記録 `verification.json` と一致したものだけを使う。配布ZIPは非秘密の生成物（固定SHA照合済み）として運搬できる。これによりroot CloudShellにGitHubの長期資格を持ち込まない。現在の手渡しbundleはこの方式の輸送手段であってAWSの正本ではない。
- 実環境限定記録: `binding.json`、`auth.json`、exact S3 object VersionId/CFN TemplateURL/role ARN、private-journal、認証秘密、SSMの値と実ユーザー識別子は本人の限定アクセス環境だけに保持。Gitへの資格・private JSON・ログ原文の登録は禁止。明示の識別情報が必要な場合も共有範囲を拡大しない。

### 2. 固定版ごとの再現と適用ゲート

1. 通常の認証済みGit環境でレビュー済みのcommitを固定し、変更対象のファイルdiffと `verification.json` の元ソースSHA256を照合する。READMEの独立一時環境・固定Python/依存・DDB Localで検査、東京向けCFN lintを実施する。依存を環境に混ぜず、実AWS資格を渡さない。例はREADMEのコマンドを使用する。Python 3.12.16と既存の依存closure、固定候補のLambda ZIP SHA256 `fa39cf5540a5a08cd17d58a38137c29e81910e2e7b0c00607eb41f960ce6d3a9` は過去実測であり、新しい版の結果へ流用しない。
2. 初回のrootは一度、東京CloudShellで [BOOTSTRAP-HANDOFF.md](BOOTSTRAP-HANDOFF.md) の固定bundle・hash・MFA・既存adminの実権限・増枠・期限・費用を照合し、閉鎖段階のみを作成（本人が同意しCREATEを入力した場合だけ）。事前閉鎖の物理IDを得るためのimperative操作も全コードで版管理。手動コンソール変更を正本にしない。作成の状態不明時はprivate journalと正規readbackのみ、再試行・ID再生成しない。
3. MFA adminへ切替、`prepare_operator.py` が実bindingに拘束したパラメータを生成する。既存の固定template version・S3 artifact・専用CFN role・stack/phase名を用い、`initial` → `metadata` → `ingress` → `dispatch` → `close` の段階ごとに `create-change-set` → `wait` → `describe-change-set` で追加/更新/削除/置換を確認。変更セットを作ることは適用ではない。必要なgateを本人が確認した段階のみ `execute-change-set` → stack完了wait → exactリソースをreadback。変更セットで全サービスの副作用が予見・保証できるとは扱わない。CFNの管理外の閉鎖API本体/SSM/IdPを含む操作もBOOTSTRAP-HANDOFFのexact手順・承認・読戻しで記録する。既存scopeより権限を増やさない。
4. 7日内の停止・廃止は同手順E（先に閉鎖→失効→stack→残資源→pilot権限detach、24時間cleanup猶予）。廃止状態の確認を版適用履歴に記録。停止・失敗は再現を伴っても同じ発火を繰り返さない。

### 3. 適用履歴（Gitに残す非秘密記録）

適用された版と「作成予定／適用／読み戻し／失敗／停止・削除」を別の状態として記録する。次は記録形式の例であり、実際の適用結果ではない。

```json
{
  "environment": "assistant-bridge-pilot-tokyo",
  "git_commit": "<reviewed exact commit>",
  "template_sha256": "<source definition hash>",
  "rendered_template_sha256": "<actual bound definition hash>",
  "artifact_sha256": "<verified build digest>",
  "phase": "initial",
  "change_set_evidence_sha256": "<sanitized evidence digest>",
  "private_binding_reference": "<private local ledger alias>",
  "approved_at_utc": null,
  "executed_at_utc": null,
  "readback_at_utc": null,
  "state": "planned"
}
```

実際のVersionId、変更セットID、ARN等はprivate ledgerに保持して同一版と相関する。Git記録のconfirmedは実行成功とexact readback成功後だけ。未デプロイを成功と書かない。CFN drift検出は候補だが、現行policyにDetectStackDrift等の権限は付与していない。現行pilotでは既存のreadbackを使用する。将来、対応資源と最小読取権限を別途検討し、CFN対象外のroot先行資源も独立照合する。

### 4. 異なるGit版への更新とroot不要化の残条件

現行pilotのoperator grantは承認した**一つのS3テンプレートVersionIdとZIP**、同一stack/role、有限phase、期限に限定。現在の固定版のphase更新・通常停止・片付けはMFA adminで行う設計だが、`git switch` だけで新規版を適用できるという意味ではない。新しいversionを同じpolicyで実行できないのは意図した安全境界である。再発行のため旧sentinelを消去したり、CFN service roleに自己権限変更を与えない。

恒久的な複数版更新を行う前には、専用のリリース承認・デプロイの分離を別段階で設計する。汎用adminに長期キーやAdministratorAccessを付与せず、本人のMFA短期認証、専用・固定の上限境界、承認済みartifact versionを登録する手段、exact変更セットの確認、更新権限の失効/cleanupを整合させる。権限更新を自分で承認する経路、任意policyの書込み・境界解除、他stack/roleへの横展開は不可。新しい版の登録・権限境界・アクセス分析・実env検証が揃うまでは、従来の固定一版pilotを自動更新しない。

既存の7日固定pilotをまず実施するなら、現行Git上のコード/固定bundleで要件を満たせる。長期の繰返し更新もrootの通常再操作無しで開始したい場合は、上記リリース権限側の設計を初回構築前に確定する。現在、AWS上にリソースは作成されておらず、後者の権限構成・実適用はどちらも未確認。

公式一次資料：[AWS IaC方式比較](https://docs.aws.amazon.com/prescriptive-guidance/latest/choose-iac-tool/choose-tool.html)、[CloudFormation変更セット](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-cfn-updating-stacks-changesets.html)、[drift detection](https://docs.aws.amazon.com/AWSCloudFormation/latest/UserGuide/using-cfn-stack-drift.html)、[AWS CLI短期ブラウザ認証](https://docs.aws.amazon.com/cli/latest/userguide/cli-configure-sign-in.html)。現在のadminのMFA条件・既存CloudShell手順を優先し、ローカルAWS CLI認証やGitHub Actions OIDCを新規に導入する場合は権限・適用先・費用を別レビューする。

## 初回・版更新の操作単位（2027-01-02）

Git上の固定版/定義/手順/適用記録を正本とし、すべてを一個の操作にまとめる必要はない。初回は閉鎖基盤、成果物登録、IAM委譲、アプリ構築、段階的なmetadata/ingress/dispatch試験を独立の境界として扱う。版更新は専用の通常code更新roleと旧版のrollback読取り/settle、構造を変えるIaC更新は事前diffと限定権限の別工程、閉鎖/片付けも別工程。[版更新と移管の候補](RELEASE-AUTHORITY.md) に依存条件と合成検証を記録。なお既存の一版bootstrap_owner.pyは確認済みの一括実行で、部分失敗時に再実行しないjournal fenceを持つ。分割版の実行手順・既存観測の再利用はまだ実装・検証していないため、現時点の実行許可とはしない。

### 独立した初回閉鎖構築CLIのオフライン候補

[BOOTSTRAP-STAGED.md](BOOTSTRAP-STAGED.md) のpreflight（読み取り）、closed（物理基盤）、artifacts（S3推奨15分待ち後）、delegate（限定IAM）に分割。既存共通関数と固定テンプレート・配布物は維持し、各stage個別の承認・排他・create-only journal/厳密readbackを追加。この候補の旧一括CLI直接利用は拒否する。旧固定版は別に保全しており、未確定結果の再実行はしない。Python3.12.16、既存合成55件＋段階試験13件の68/68、5独立負対照で失敗し元byte復元後68/68。実AWSとは未接続。次は固定の生成手渡し物と各手順の実施条件を確定する。
