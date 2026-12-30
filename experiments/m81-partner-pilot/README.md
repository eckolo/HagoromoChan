# M81 AWS 第1フェーズ：AssistantBridge 専用合成 ping/pong

このディレクトリは羽衣ちゃん（Dot）と文鳩（Grok Bot）の単発AWS経由相互連携だけを検証する。既存Dropbox新聞配信、SSP、公開ニュース、Events、Scheduler、定時収集とは独立。実AWS資源・資格・外部POST・課金は未実施。対象外を復活させない。運用・承認・停止は [IAC-OPERATIONS.md](IAC-OPERATIONS.md) および [本人手渡し手順](BOOTSTRAP-HANDOFF.md)、設計は [m81-aws-phase1.md](../../docs/design/m81-aws-phase1.md)。

## 合成契約（第1フェーズのみ）

- Dot用 `/mcp/dot`: `partner_request_create(request_id,expires_at)`, `partner_request_status(request_id)`, `partner_result_get(request_id)`。
- Bot用 `/mcp/bot`: `partner_request_get(request_id)`, `partner_result_submit(request_id,request_digest,result_digest)`。他roleのtoolは発見・実行不可。両role JWTはAPI Gatewayが署名検証、handlerもissuer/audience/subject/scope/exp、exact route、試験期間を照合。
- createの引数はUUIDとUTC epoch秒のみ、最大30分。固定合成ping以外の入力（任意テキスト含む）は拒否。DynamoDBの専用partitionに一件のsentinelを条件付き保存し、発火権を先に永続化（dispatch_state=unknown）。成功が確実なclaimの呼出しだけ外部POST一回、応答200ならacceptedを記録。成否不明・HTTP非200・応答喪失でも再発火せず観測のみ。同一ID・同一digestは観測、別ID/相関違いは拒否。一件上限をTTLや削除で再解放しない。
- Webhookは `https://api2.cursor.sh` のみ、Dotの専用SSM SecureStringからURLとBearerを取得し、TLS検証、redirect/自動再送なし、5秒以下の単一HTTP呼出し。送信本文はschema_version=1、kind=partner_ping、request_id、expires_atのみ。URL/認証/応答原文は記録しない。SSMやHTTP不明も再発火しない。HTTP200とBotの完了を区別。
- 文鳩の単発routineはWebhook中のIDだけを用い、専用Bot MCP getで固定ping・request_digest・expected_result_digestを取得し、固定pongとしてsubmitする。LLMにハッシュ計算を依頼しない（getが期待digestを提示する）。書込みtoolの正規承認要求は回避しない。結果receiptが書込まれたこととルーティン最終完了・SSP配信は別。
- digestは UTF-8 compact sorted JSONのSHA256。requestは kind=ping/request_id/expires_at、resultは kind=pong/request_id/request_digest。result/outboxは永続DB同一atomically committedの同一receipt。Bot get/submitとDot status/result_getは論理期限内のみ。結果の取得時に必須相関・receipt一致を確認。出力不明の場合は同一IDのstatus/result_getに限る。outboxは内部整合証拠であり外部イベントではない。
- 一件の正式合成試験時、元のSSPスレッドへの返答は羽衣ちゃんの通常の会話機能で行う。製品コードは変更しない。

OAuth metadataの公開は `GET /.well-known/oauth-protected-resource/mcp/dot`・botのみに限定。resource、authorization_servers、scope、bearer method以外は返さない。公開メタデータへの無認証到達とMCPデータ認可は別。公式authorization code+PKCE/client metadata・正規callback・実tokenのaud互換性・実JWT署名の検証は後続gate。API GatewayのJWT拒否が resource_metadata challenge を返すとは仮定しない。実Grok/ChatGPT接続と書込承認、本人による初回アカウント・費用条件の確定は残る。

## オフライン再現

Git固定のPython 3.12系、[requirements.txt](requirements.txt) の全依存を専用一時領域へ正規PyPI等から取得。DynamoDB Local 3.3.2 公式配布ZIP/TGZのSHA256を独立照合（記録 `7a94eb65f81aee270738751a4e5e3e6a7ad02a5d25194f55b83e08ec2ba6342b`）。専用クラウド作業環境でテストする。実資格を使わない。テストはloopbackのみ・fake credentials・telemetry OFFで行う。

```bash
python3 -m venv /tmp/m81-partner-test
/tmp/m81-partner-test/bin/python -m pip install -r requirements.txt
# DDB_LOCAL_DIR は公式配布をSHA256照合済みの展開先
DDB_LOCAL_DIR=/path/to/verified/ddb AWS_EC2_METADATA_DISABLED=true \
  /tmp/m81-partner-test/bin/python -m unittest -v test_ledger.py
# 別途専用DynamoDB Local (-inMemory -sharedDb -disableTelemetry) を起動、loopbackのURLを指定
M81_DDB_LOCAL=http://127.0.0.1:48184 AWS_EC2_METADATA_DISABLED=true \
  /tmp/m81-partner-test/bin/python -m unittest -v test_wire.py
# 終了後、今回起動のDDB Localを停止・今回の一時データだけを除去。
```

CFNはcfn-lint 1.64.0の東京指定でローカル検査。AWS SDKを含むZIPは exact pin、wheel RECORDハッシュ、pure Python、メンバー限定、固定時刻と順序を検査してローカルで作る。アップロードはしない。

```bash
# 新規空の専用ターゲット名を指定（既存環境に混ぜない）
python3 -m pip install -r requirements.txt --target /tmp/m81-partner-sdk
python3 package_candidate.py --output-dir /tmp/m81-partner-artifact --dependencies /tmp/m81-partner-sdk
cfn-lint -r ap-northeast-1 -t template.json
```

試験・ZIPの証拠は [verification.json](verification.json)。CFN gate、実運用の承認と費用見積は運用資料を参照。ZIP/実鍵をGitへ保存せず、固定ソースと依存から再生成する。

## 本人用bootstrap・厳密IDの分離

実AWS上の名前は `assistant-bridge` に統一。M81はGit/設計の開発管理名だけ。rootは明示作成gate成立後に閉鎖API（endpoint disabled、stage/routeなし）を先行作成してIDを確定し、専用S3のexact版とrole境界、CFN service role、既存adminの期限/MFA限定pilot grantを作る。CFNはAPI IDをparameter参照し子だけ作成。role境界/ポリシー/固定テンプレートへの任意変更権限は委譲しない。Cognitoは本人同意時のみ閉鎖poolを作り、exact poolの限定設定権限をadminに付与。実IdP・AWS context/署名・MFA・OAuth・実書込は未確認、実資源作成無し。

`bootstrap_policy.py` と `prepare_operator.py` はオフラインpure生成器。`bootstrap_owner.py` は将来本人が実行するAWS操作手順で、今回実行していない（全workflow試験はfake AWSのみ）。**bootstrap_owner.py をローカル回帰として実AWSに対して起動しない。** `test_bootstrap.py` のみ合成検査。実構築前は [本人手渡し手順](BOOTSTRAP-HANDOFF.md) の承認条件・停止・片付けを参照。
