# 状況選択の合成評価

実行中のSSPと独立した、非個人・公開候補のみの比較。製品コード・設定・素材、実機データ、接続先を変更しない。M33の比較工程の作業資料であり、製品としてモデルを採用するものではない。

## 入口

Python標準ライブラリのみ。

```
python3 experiments/contextual-selection/evaluate.py --self-test
python3 experiments/contextual-selection/evaluate.py --out /tmp/selection-offline.json
```

実モデルを比較するときは、**実際にローカルモデルファイルを読み込んだことを確認済みの環境**でのみ次の入口を使う。HTTP接続先は literal loopback と正確なパスに限定し、プロキシ、リダイレクト、認証情報、ツール、実会話を使わない。ループバックのサーバー自体が外部プロバイダへ転送しないことは別途確認する。Hermesなどのエージェント経由はローカルモデル・代替プロバイダ無効・ツール/外部通信なしを確認するまで実測の対象外。

```
python3 experiments/contextual-selection/evaluate.py --endpoint http://127.0.0.1:48973/v1/chat/completions --model local-model-alias --out /tmp/selection-model.json
```

- `cases.json`: 固定の24ケース（train 12、holdout 12）。既存の任意候補（通常待機5、新着時瞬き、null）だけ。7ケースは明示的なゲートにより無発火であり、モデルリクエストを作成できない。乱数スロットは独立に固定し、選定の基準結果を検査する。
- `evaluate.py`: 直接モデルの候補JSONを検証し、期限内／不正／不明／候補外・失効を区別する。100/500/1500/2000msの予算とケースの絶対有効期限を個別に比較。モデル応答を得なかった同じ期限条件の対照も記録。1ケース1回で再試行なし。ベンチのHTTP transport timeoutは最大30秒、製品でその時間を待つ意味ではない。製品のC#の実検証はCoreの既存共通入口にあり、Pythonでの適用判定は**タイミング比較用のオフライン模擬**である。
- D1 replay: 曖昧ケースにだけ直接応答を再適用した数値。実際のHermesの速度・品質・追加処理コストは計測していない。
- D2: あらかじめ指定したローカルルール3案をtrainだけで比較して、選ばれた案のholdoutを別に確認。実際のHermesや学習、製品への自動書込みではない。あとでエージェントが提案した規則を同じ受入評価に載せられる。
- `preferred` は今回の仮の評価者判断。「忙しい・混乱の証拠があるが承認済みの固有モーションはない」場合に小さい瞬きか静止を好むという仮説、通常待機はどの適格候補も許容する。唯一の正解や実際の本人評価ではなく、比較手順の健全性を調べる。適格率と好みの一致は分ける。少数固定ケースのスコアから普遍的な自然さを断定しない。
- 返答を受けた時点のエンドツーエンド時間をp50/p95（期限到達前に結果を観測し検証できたか）で比較し、強制イベントやレースの実時間・VRAMをこの測定から推定しない。モデル実装自体が発火や権限を持つわけではない。

## 公式出所・再現方針

[llama.cpp b13842](https://github.com/ggml-org/llama.cpp/releases/tag/b13842) のUbuntu x64 CPUバイナリのSHA256をGitHub release metadataで取得・照合。sha256: `77d2cc20229571c4cbd219449eff19c3e3cd19bb414bff5e78327c066fbe22f4`。

[Qwen3-0.6B-GGUF 固定Q4_K_M](https://huggingface.co/Qwen/Qwen3-0.6B-GGUF/blob/8e42d41f70cb6c571f58c3f31bd9287b372d97cc/Qwen3-0.6B-Q4_K_M.gguf): 396704416 bytes、sha256 `b0638f08417a2d3c8652760462eb5407c6e30173cf9608ad0820757a281eea0e`。4-bitモデル容量はVRAM全体ではない。

[Qwen3-4B-GGUF 固定Q4_K_M](https://huggingface.co/Qwen/Qwen3-4B-GGUF/blob/bc640142c66e1fdd12af0bd68f40445458f3869b/Qwen3-4B-Q4_K_M.gguf): 2497280256 bytes、sha256 `7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5`。

測定は同じCPUエンジン、4スレッド、context 1024、parallel 1、非思考、温度0、固定seed 42、最大32出力トークン、選択肢をenumに限定するJSON schema。公開モデルのbyte検証と終了は作業側の一時環境で行う。CPU測定の結果は使用者のRTX 5050 Laptop実速度・空きVRAM・実アプリ負荷を表さない。

## 品質の再照合と独立レビュー

[目的・全Trigger分類・Hermes実行条件・比較の次工程](results/20270101-quality-scope.md)。先行24ケースは境界・実測の基礎のみ。速度や静止選好を選定品質と同一視しない。閉じたD2提案のオフラインレビューは `python3 policy_review.py --self-test`、`python3 policy_review.py --train-packet`、`python3 policy_review.py --proposal <file>`（任意の外部JSONは不信データとして検証）。ユーザーまたは本番の設定を変更しない。実Triggerの独立棚卸しは `python3 coverage_review.py ../../src/HagoromoChan.Desktop/MotionTriggerCatalog.cs ../../src/HagoromoChan.Desktop/MotionIdleCatalog.cs --self-test` をこのディレクトリで実行。これは実時間の選定品質ではない。

## 直近実行を使う品質対照

`quality_cases.json` に固定20例（8対、4対ずつtrain/holdout、補足4例）、同じ候補と状況で直近の実動作だけが違う仮説を置く。`python3 quality_compare.py --self-test` または `python3 quality_compare.py --out /tmp/quality-controls.json`。後者は同一選定機会の分布対照と合成の長時間列を測るのみ。正式ローカルモデルが確認できた環境では、従来と同じ literal loopback 限定で `--endpoint http://127.0.0.1:48973/v1/chat/completions --model local-model-alias` を追加。仮の選好ラベル、split、測定結果はモデル送信入力に含めない。単一候補は問い合わせなし。製品の実再生入口と安全境界はCoreテストで検証する。[品質対照の結果](results/20270101-quality-trajectories.md)。

履歴の有無の実モデル同条件比較は [実結果](results/20270101-quality-models.md)。履歴空の対照は `python3 quality_history_control.py --endpoint http://127.0.0.1:48973/v1/chat/completions --model local-model-alias --out /tmp/quality-history-empty.json`（検証済みのローカルモデル限定）。

[候補別の意味と履歴要約・順位補正の実測](results/20270101-rank-models.md)。`semantic_rank.py --self-test`、`--split train|holdout --out <file>` はオフライン対照。実測は同じloopback制約と `--endpoint`、`--model` で実施。Sim*は実製品の候補ではなく独立の意味選択仮説。

D2の基準提案は [独立評価設計](results/20270101-d2-design.md) に記録。`python3 policy_proposal_study.py --self-test`、`--out <file>` で合成時間列とレビューの対照。`--endpoint`、`--model` は確認済みのliteral loopbackモデルにのみ指定する。製品設定や基準を自動変更せず、未受入の候補を発火しない。

[見直し提案の実モデル比較結果](results/20270101-d2-models.md)。実際の本人フィードバックではなく4つの合成プロフィールであり、製品の自動変更はない。
