# 初回分割構築の固定配布物（未適用候補）

- 使用する展開元ソース：Git commit `7197b1f14f9570c1f57bb309b92a38f877385c05`（第四単位）
- 配布物：`AssistantBridge-staged-handoff-7197b1f1.zip`、18,704,439 bytes
- SHA-256：`a4bed19026920dd09ab82ce21621d154288d5f44692c2e99e2f90da022219bbc`
- 生成器：`package_staged_handoff.py`。ソース9ファイルのGit blob SHA、元配布物と内側Lambda ZIPのサイズ／SHA256、template/boundaryの旧版との完全一致を検証。ソースは上記固定版の原文、元配布物は `AssistantBridge-pilot-handoff-b2ed9e56.zip`（18,087,100 bytes、SHA256 `4f4e53bfd25a53ed58bffe20cc367f23af6d8cb359eb6a1eae66100cb91faab5`）。旧一括起動スクリプト、旧手順のコピーはしない。
- 生成器は外部通信なし、順序固定・ZIP_STORED・日時1980-01-01・固定mode、出力create-only、12メンバーのSHA256SUMSとGit revisionを含む。二度独立作成して完全同一、CRCと展開manifest全12件合格。ソース変更、旧元ZIP変更、既存出力上書きの3負対照で拒否。実AWS操作なし。旧直接一括CLIも明示STOP。
- ソース固定版の `BOOTSTRAP-STAGED.md` にある段階別手順を使う。外側SHA256と内部manifestを検証し、実際の承認を得た段階のみ実施。初回read-only preflight、以降の資源作成・登録・IAM委譲は別の明示承認で進む。旧root一括の実行保留は解除しない。実アカウント情報・資格・private journalはチャットへ送らない。

再構築（ローカル、AWS通信なし）:
```bash
python3 package_staged_handoff.py --source-dir <展開済みの固定版experiments/m81-partner-pilot> \
  --old-handoff <検証済み旧手渡しZIP> --output AssistantBridge-staged-handoff-7197b1f1.zip
```
生成器が参照する元ソース版と生成器自身を記録する版は別。元ソースSHAを後続コミットに置き換えない。この文書は配布候補の再現性記録で、実配布や構築・版更新・cleanupの実施記録ではない。
