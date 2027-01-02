# AssistantBridge: 独立した初回閉鎖構築の手順候補

この文書は検証枝にある未適用の手順。既存の固定一版pilotは旧固定版に保全し、新聞・Dropbox・SSP・他のAWS資源は変更しない。本手順を本番AWSで実行した実績はない。正規の固定配布物と明示承認の成立前に実行しない。

## 選んだ構成

既存の固定一版のCFNテンプレート・Lambda配布物・権限内容を再利用し、初回の基盤構築、成果物登録、限定IAM委譲を独立したコマンドにする。旧bootstrapの共通処理を小さな責務別関数に分け、二重の実装にしない。新しい配布物のbootstrap_owner.pyはhelperとしてのみ利用し、直接の一括実行を拒否する。旧固定版の一括手順・固定配布物は別の歴史的候補として保持する。

- 手順0、preflight: 既存root/MFA登録・adminの対象範囲・東京quota・物理名衝突・Git固定版の成果物shaを読取り。**AWSへの書込み無し**。個人用planを保存。
- 手順1、closed: preflightを再読取りし、独立ゲート `CREATE-CLOSED <stack>`。閉鎖API（stage/route/authorizer/integrationなし）、選択時のみ閉鎖Cognito Essentials（domain/DCR/ユーザー/クライアント/resource serverなし）、専用bucket（region・所有者・public block・暗号化・versioning）を作成・読戻し。**ZIP登録・IAM付与なし**。正規の物理IDを私的保存。
- 手順2、artifacts: S3公式推奨の最初のversioning反映待ち15分を、実際の閉鎖状態読戻し時刻から保守的に計算。早ければ読取りのみ停止、解禁UTCを出力。独立ゲート `STAGE-ARTIFACTS <stack>`。同一account/root・閉鎖資源・versioning・空bucket・固定原本を確認してから、If-None-Match: *・expected-bucket-owner付きのcreate-only PUT。exact ZIP/CFN template bytes, VersionIdとSHAのheadを照合。**IAM付与なし**。
- 手順3、delegate: artifactの正規完了とbindingのplan/physical/版/期限相関、同じaccount/root/admin、IAM名衝突、閉鎖API/Cognito、bucket/VersionId/shaを再確認し、個別ゲート `DELEGATE <stack>`。旧固定一版と同じruntime境界、CFN role、有限MFA grantを生成・AWS側ValidatePolicy/実文書/信頼/添付読戻し。**CFN stack、公開、route、secret、Webhook未作成**。
- 後続は旧 `prepare_operator.py` と既存手順のidentity/initial/metadata/ingress/dispatch各独立段階。実際のOAuth互換、明示承認、単発sentinel、費用/7日+cleanup24hの制約が揃って初めて行う。通常版更新・構造変更・片付けの追加権限は別候補でありこの初回固定権限へ混ぜない。

## 固定版からの実行形式（候補のため現時点では実行しない）

生成済みの手渡しZIPをrootで開いた東京CloudShellへ入れ、展開後に添付manifest全体を検証する。ここでの `GIT_REVISION.txt` は固定Gitソースの識別子を含む生成用非秘密ファイルであり、単に手入力のSHAを信頼しない。実ソース/使用成果物の照合は配布側と本人が実際に行う。長期キーは不要。private directoryを本人の環境に残す。

```bash
sha256sum -c SHA256SUMS.txt
REV=$(cat GIT_REVISION.txt)
SUFFIX=$(python3 -c 'import secrets; print(secrets.token_hex(5))')
STACK="assistant-bridge-p1-${SUFFIX}"
OUTPUT="owner-${SUFFIX}"
# 手順0：AWS読取りとローカルplan保存だけ
python3 bootstrap_staged.py preflight --bundle . --output "$OUTPUT" \
  --git-commit "$REV" --stack "$STACK" --days 7 --identity-mode cognito \
  --template-sha256 7d6855d9199d48c2ad0d7dda428469c3225e6fde50e6124db59eb90284b7d270 \
  --boundary-sha256 e06a397497baf2235bbcb6bce7a7e6fd2fff72d7f96f9a4b790f14b60edbbba8 \
  --zip-sha256 fa39cf5540a5a08cd17d58a38137c29e81910e2e7b0c00607eb41f960ce6d3a9
```

各段階の実結果と次工程の承認を確認してから、一度ずつ実施する。ひとつのコマンドに繋げず、先の出力を見てから進む。

```bash
# 手順1：閉鎖物理基盤だけ
python3 bootstrap_staged.py closed --output "$OUTPUT"
# 手順2：出力された解禁UTC以後、成果物だけ
python3 bootstrap_staged.py artifacts --output "$OUTPUT"
# 手順3：閉鎖/VersionId再確認後、限定IAM委譲だけ
python3 bootstrap_staged.py delegate --output "$OUTPUT"
```

各ゲートの書込みに進む前には `CREATE-CLOSED`／`STAGE-ARTIFACTS`／`DELEGATE` と表示された同一stack名を実際の承認がある場合だけ入力。15分待ち中にrootをログアウトしてよい。後続は同じprivate plan directoryを使用し、root再認証/readbackを行う。Gitから確定する配布manifestのshaはまだ用意中であり、この文書の例だけで実行可能とはしない。

## 不成立時の境界

各段階の `.attempted.json` は外部writeより前にcreate-onlyでfsync、個々のAWS writeも既存journalが記録する。正常な読戻し後だけ `.verified.json` をcreate-onlyで固定。planの編集、別account、成果物digest/版、private mode、同時実行、期限、物理ID/閉鎖、予期しない既存物、途中失敗、結果不明で停止する。確定済み段階を再実行しない。時刻待ちでwrite未着手の段階は解禁後に読み取りを再確認できるが、attemptedが残った段階はauto resumeしない。私的journalと残資源のexact観測から別の修復/片付けを検討する。

Cognitoの子、bucket ownership/暗号化/closure、S3チェックサム/VersionIdの読戻し等はfake providerで検査したが実AWSの返却と適用は未検証。planのgit_commitは記録用であり関数が自動的にGitソース来歴を証明するわけではない。AWS root MFAは登録確認と本人の明示確認であり、CLIが現在のMFAコンテキストを完全に観測したと主張しない。成功時に本人はPASSだけを羽衣へ連絡し、実ID/secret/journalをチャットへ送らない。
