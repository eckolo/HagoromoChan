# M81 synthetic pilot: 未デプロイの独立候補

[試行条件・公式料金・終了条件](../../docs/design/m81-aws-pilot.md)／[IaC操作条件](IAC-OPERATIONS.md)

このフォルダのコードは実AWS・Grok・Dotへ送っていない。既存SSP Relay/Tunnel/会話や本番サービスから独立。受領/分析テストの正本はDynamoDB、event outboxは未配信の内部記録のみ。MCP Events購読・callback dispatch・SSP着弾は未実装。旧2025-11-25 MCP JSONのHTTP API v2 Lambda入口、OAuth/JWT authorizerの検証済みcontextを照合する候補（実署名検証とOAuth discoveryは接続条件決定後）。認証済みの同一role GET→405、POSTのみ操作、匿名routeやfunction URLなし。

- `receiver.py`: 128KiB/UTF8/JSON duplicate/Unicode/整数/深さ/件数、RFC8785の安全整数subset、role/feed/絶対期限・sessionless tool route。実運用の必須固定digest許可リスト1..16、安全な6種合成結果だけ。旧MCP toolはpublisher:publish、analyst:list_pending/claim/commit。MCP内エラーは2xxを含むことがあり、成功は正本receiptで判定。
- `ledger.py`: DDB誠実な原子保存（原稿/job/outbox/受領数）、訂正の同一feed/先行時刻、確定済み同ID同digest、contents競合、結果応答消失後の再確認、100レコード上限、CAS claim/commit・絶対expiry・再利用禁止claim墓標・最大5試行。原稿受領/分析/未送信outboxを分離。
- `signing.py`: Standard Webhooksのexact body/HMAC、同一IDと再試行時刻、改変・期限の拒否の純粋関数。公式外部登録やURL接続を実行するものではない。
- `make_fixture.py`: start UTCと専用feedから手動＋7日分の同一UUID/本文/digest、期待分類を固定生成、上書き拒否。editionだけ送信の対象。実scope追加を発行者に認めない。
- `template.json`: 初期IngressEnabled=NO、PilotApproved=YES必須、東京、専用1feed IAM LeadingKeys・2役割、別API gateway routes/authorizers、Lambda2/128MB/ARM/同時実行数制限、DDB on-demand/ログ2。専用の認証・物理資源停止のgate。S3 exact package VersionId必須、リソース作成は未承認。
- `requirements.txt`: 7種のSDK依存を固定。Lambda標準同梱の未固定SDKを使用前提にしない。`package_candidate.py --dependencies <固定pip --targetディレクトリ> --output-dir <ローカル専用ディレクトリ>` はSDK RECORD SHA/容量と余分なファイルがないことを照合、固定時刻ZIP。アップロードしない。

## 再現するローカル検査

AWS公式[DynamoDB Local](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/DynamoDBLocal.DownloadingAndRunning.html)の現行案内から `https://d1ni2b6xgvw0s0.cloudfront.net/v2.x/dynamodb_local_latest.tar.gz` をダウンロードし、公式.sha256と照合した版3.3.2、SHA256 `7a94eb65f81aee270738751a4e5e3e6a7ad02a5d25194f55b83e08ec2ba6342b`。OpenJDK21、Python3.12.16、Boto3/Botocore1.45.9、SDK閉包全7種。AWS credential profileは /dev/null 相当、明示dummy keys、localhost ephemeral port、telemetry disabled、ファイルバックエンドのDDB Localを専用一時ディレクトリで起動・終了。テストは本番AWSではない。

```sh
# ローカルに公式archive取得、チェックサム固定/展開済みを前提。
python -m pip install --target <専用依存ディレクトリ> -r requirements.txt
DDB_LOCAL_JAR=<検証済みローカルjar> PYTHONPATH=<専用依存ディレクトリ> PYTHONDONTWRITEBYTECODE=1 python -m unittest -v test_receiver test_ledger test_signing test_template
python make_fixture.py --feed m81-synthetic-example --start 2027-01-01T00:00:00Z --out <専用新規フィクスチャ.json>
python estimate_cost.py
```

例の日時は予約・実試行日時でなく、ローカル生成だけ。正式開始時は承認済みUTCに置き換える。

### 統合検査（2026-12-29 JST）

- 復元後の全35/35 PASS。transport 14、DDB Local実取引8、実HMAC照合1、IaC安全境界/packaging12。実DB transaction前・後の応答消失を注入、実DDBへの競合CAS・原稿/分析永続化・DBプロセス再起動・絶対終了時の論理拒否・原稿未送出outboxを独立確認。実Lambda handler API Gateway形式のJWT fixture＋真のローカルDDB transactionを通し、未認可/未承認digestはledger初期化0、HTTP2xx業務競合、正本receipt一致を確認。実Auth署名、managed AWS/API Gateway、ネットワーク、実Grok/Dot、callback購読は未実証。
- RFC8785公式UTF16順のgolden、復元前に同アルゴリズムを独立rfc8785==0.1.4と10000件対照し一致。float拒否。実HMAC期待値はOpenSSLで別計算、body改変/失効/ID変更を拒否、再生成同一event ID/別署名時刻。
- cfn-lint 1.64.0、東京schema：exit0/warn0。固定SDK7種2920ファイル+2 source、RECORD SHA/サイズ検査。実ローカルZIPを2回生成し同一、18,544,234byte SHA256 `f73647dde788ff9b0b7d9e5ea527c859ffc3ef6e3b392893aa4561b90e442b23`。ZIP/キャッシュ本体をGitに登録せず、S3にも置いていない。生成器と固定ソース/依存で復元する。
- 元の設計合成の反復ではなく実AWS提供のローカルDBエンジンでトランザクションとデータ再起動を検査した。managed AWSの認可/地域/稼働料金/耐久性/スロットル/実ネットワーク障害の保証に置き換えない。

本人が決める具体条件・料金と停止は[試行計画](../../docs/design/m81-aws-pilot.md)。AWS・IdP・実Grok/Dot接続が確定するまで実行しない。

### 追加Events候補の再現（初期候補35件とは別）

[設計・公式仕様・追加費用](../../docs/design/m81-aws-events.md)。`event_store.py`, `events.py`, `safe_webhook.py` は任意拡張。`requirements-test.txt` はAES-GCMローカルKMS代替fixtureのみ、Lambda packageに含めない。`openssl`による一時自己署名テスト証明書が必要。ローカルSDK＋test依存を入れ、上記の unittest に `test_events test_safe_webhook` を追加。実HTTPSのdialはループバックへ明示注入、実AWSアカウント・実callback・実購読にはアクセスしない。実KMS権限/署名済みJWT/IdP早期取消とOAuth discoveryは別途検証、Events既定OFF。初期記録 `verification.json` を上書きしない。

追加候補の検査結果は `events-verification.json`。全56件＋追加の正規HTTP handler/実DDB結合1件、合計57/57。東京cfn-lint 1.64.0 exit0/warn0。固定ZIP2回同一、18,558,739 byte SHA256 `0a77ffcf569025764fd052a68aa3d4079b6d43085be6a35094e50eca0caa3bd4`。従来の固定35件の記録とは別であり、登録・実送信は行っていない。
