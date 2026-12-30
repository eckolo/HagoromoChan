# M81 第1フェーズ：AssistantBridge 専用AWS運用

実AWSの名前は機能名 `assistant-bridge`。M81は開発管理名のみ。既存16/33/39件等の試験履歴はGitに保持。今回の方針は [本人手渡し手順](BOOTSTRAP-HANDOFF.md) が正本（旧版のtemplate-body、API本体のCFN作成、一方向新聞、PC直公開、Events/scheduleの案は今回使わない）。

- root：本人の明示作成条件・費用・期限・OAuth選択成立後にだけ、一度のbootstrapで閉鎖APIを事前作成してexact IDを取得。版固定の専用S3 staging、role境界2つ、専用CFN service role、既存adminの有限MFA限定pilot grantを作成。先行Cognitoは本人選択時だけ未公開状態。既存adminや無関係資源を変更しない。作成は現在未実施。
- CFN service role：専用stackのみに使い、runtime role作成とinline policy設定はroot作成の対応する固定permissions boundaryが必須。境界の削除/付替え/版更新、trust変更、任意role作成、operator自己変更は不可。API childは事前発行済の物理IDだけに限定。V2 childタグ継承を仮定しない。rootが版固定template/ZIPをS3 staging、CFN operatorの変更セットはexact TemplateURL・CFN role・stack ARN・finite phase名前だけ。AWS権限・dependent actions・MFA条件は実環境で検証後、拒否時は緩めず停止。
- admin：正式OAuth設定、初期閉鎖CFN、metadata、JWT data ingress、dispatchの各承認gateを担当。JWT署名とissuer/aud/sub/scope/expは前提、書込のユーザー承認を回避しない。AppのAWSアクセスキーは発行しない。Webhook秘密はDot専用のStandard SecureStringにのみ本人が設定・Bot明示Deny。
- 片付け：先にendpoint disabled、routine停止、資格失効、stack→exact API→必要な専用pool/secret→S3 exact版→CFN専用role/境界を消去、owner adminからpilot grantだけdetach。試験期限＋24hの削除猶予、作成は期限内。自己権限の任意変更を防ぐため最後に権限を外す。無関係なadmin本体/MFA/preflightを消さない。途中失敗は閉鎖状態・残実資源を観測、再発火/作成再試行をしない。詳細なroot/CloudShellコマンド、Cognitoの正式判断、費用見積、公式参照は [本人手渡し手順](BOOTSTRAP-HANDOFF.md)。

今回の合成検査は実AWS/JWT署名/IAM評価/Access Analyzer、正式ユーザー/書込承認/外部Webhookを実測していない。M81全体完了ではない。
