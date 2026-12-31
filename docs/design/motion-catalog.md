# モーションデータと起動定義の分離（M128 設計）

2026-12-31 JST。本人の再指示：モーションデータとモーションの起動タイミングを別データ種別として管理し、後者のパラメータに前者への参照を含める。本書はM128の全体設計であり、製品コード、承認済み演技、現行の起動条件または運用を変更したものではない。実装はM126の先行共通bowと並行候補との境界を調整した段階で着手する。M126の個別作画改善や共通bow先行実装をこの全体分離の完了とみなさない。

## 1. 既存の合意と問題

- [M53 共通再生モデル](../milestones/M53.md#共通再生モデルmgmt-54)：変わらないモーション定義と再生中の位置・状態を持つインスタンスを分離。素材・区間・期間・反復・切替境界をモーション定義とし、入力契機からの対応付け、再生順・中断判定、描画を分離する。種類名別の例外を増やさない。
- [M41 実装順](../milestones/M41.md#実装順の確認2026-11-28-jst)：起動・右クリック・開窓・閉窓の4契機を別定義し、イベントから共通モーション定義へ接続する。
- [M33 個別プレビュー・既存モーション一覧](../milestones/M33.md#2026-12-19-追加目線だけの動きと既存モーション一覧)：イベントが別でも同一動作なら重複させない。待機候補、強度、重み、休止と描画を分け、同一定義から通常再生とプレビューを導出する。
- [M21](../milestones/M21.md) と [AGENTS](../../AGENTS.md)：宣言的な型付き定義、共通フェーズ・入力優先・終了、独立期待集合と負対照を維持。M09/M21/M53の受入完了を作り直す要求ではない。

当初の設計例は先行合同固定 23177f9199dbc77927c8c836ffce0fe2b7c7b85f の `CharacterReactionState.MotionDefinition` と `Motions`。Pose、Artwork、Timeline、CustomTimeline、Aim、Visible、Coalesce、WhileMenuOpen、ShutdownPlaybackLimitMs、Preview、Context等が同じレコードにあり、イベント種別を変えると素材や時間も同じ行へ再記載しやすい。一部（Farewell/Shutdown、左右peek等）は既に共通参照だが、一部では同一演技の別データ化や素材変更に無関係なイベント期待値の書き換えが起きる。起動と閉窓を同じ礼にしたいという今回の指示は、この構造上の問題を明確にした。

## 2. 正本：2つの種別、1方向の参照

Gitで版管理する二つの独立した型付きカタログを正本とする。各IDの定義を一箇所に置き、コピーした値ではなく参照する。大きな単一のイベント列は正本としない。移行過程では型付きC#宣言を専用ファイル（例： `MotionCatalog.cs` と `MotionTriggerCatalog.cs`）へ分離し、最終的に製品に同梱する独立した宣言データ（例： `Motions/motion-catalog.json` と `Motions/motion-trigger-catalog.json`）へ移行可能とする。データ化済みIDをコード側へ再定義しない。動的処理は有限の型付き戦略ID・グラフを参照し、JSONから任意コードを実行しない。物理配置・形式を変えても以下の論理スキーマと参照規則は共通。

| 項目 | モーションデータ（MotionData） | 起動定義（MotionTrigger） |
| --- | --- | --- |
| ID | MotionId（不変で一意、ラベル/イベント名とは別） | TriggerId（一意） |
| 何を持つか | 演技の内容、素材、時間、自然な復帰・切替位置 | いつ/なぜ起動するか、どのMotionIdを使うか |
| 素材 | AssetSetRef、フレーム/レイヤー、描画方式、DPI/セル寸法/アンカー、使用する素材版 | 直接のPNG名や座標を持たない |
| 時間 | 演技中のフレーム/区間露出、反復/終端、動作固有の安全yield/marker | 起動までの待機、候補間隔、抑止、終了/可視条件、必要ならイベント固有の正面休止 |
| 並行制御 | 素材の自然な境界・必要な描画準備情報、sampling cadence | 優先/集約/期限、発動条件の再検証、入力/終了などの既存共通方針、許可されたイベント固有境界 |
| 方向・状態 | 許可する方向/初期姿勢/variantと値域 | 方向や入力パラメータの選択方法、候補条件 |
| プレビュー | 同じMotionId/variant/segmentへの単発キー・表示名、alias | ユーザー向け用途は参照されるTriggerIdから集約。単発は発動しない |

参照は TriggerId → MotionRef(MotionId,許可されたvariant/param) → MotionData → AssetSetRef の一方向。MotionDataは特定TriggerIdを呼ばず、発火・キュー・実イベント内容を知らない。複数のTriggerIdから同じMotionIdへ参照可（多対一）。素材集合はMotionData側に従属するID化された資源表とし、同じ絵・レイヤーを複数MotionDataから参照できる。素材共有だけで演技の時間/意味まで同一とみなす必要はない。

各カタログにschemaVersion、明示的な型、厳格な必須/任意欄、許可値を定義。MotionId/TriggerId/AssetSetId/VariantIdは型を分け、小文字ASCIIの安定キーを使い、変更時のaliasを管理する。イベント名や日本語表示名の変更でMotionIdは変えない。既存のPNG/パックのキーを無断改名しない。正本はGitの製品コードと同じ固定版で供給し、個人用設定、実会話データ、未承認外部命令を含めない。

## 3. 具体スキーマ

### MotionData（演技）

- `motionId`, `label`, `intent`, `kind` (IndexedSequence / Loop / LayerExpression / DirectedGraph / LegacyProgress / Rest)。同じ演技の参照先と、似ていても別演技とする理由を記録。
- `assetSetRef`：版・相対リソース名・セル一覧/命名、元キャンバス・フレーム幅高さ・接地支点/上余白・レイヤー順/分割領域。任意のパックでは対応する正規キー/互換aliasと取得不能時の扱い。動作間の中立絵や目元レイヤーを共有するときは素材表へ1回登録。
- 固定演技 `sequence`： {cell/poseRef, durationMs, interpolationMode, safeYield, markerId?}。全区間の正の時間、乱数やイベント名を持たない。同じセルが複数の位相に出ること、正面のコマを明示的に使うことを許す。durationは原則sequenceから算出し、外部の一律時間倍率で絵の自然な緩急を上書きしない。
- `loop/graph`：反復・終端・正面への戻り、遷移辺の期間/姿勢/切替可能点、合法な方向・初期姿勢・終点の集合と許可された戦略ID。動的経路でも素材・自然な移り方の正本はここに置く。
- `sampling`：標準30ms等の必要なサンプル間隔、カスタム版の既存 cadence、prewarmの要否（Atlas/Layers/Graph状態を準備）。要求の観測時刻と準備完了後の表示時計は区別。全描画タイマーを一律に速くしない。prewarm実行の安全な時期は起動側が決める。
- `variants`：標準/カスタム等の描画方式・素材/区間・終端・cadence。標準向けの新規6セルを旧3セルのカスタムパックに強制しない。variantに存在しないセルを指し示さない。
- `previewBindings`：canonical key、互換alias、MotionId内のvariant・方向・segmentの合法な引数。1つの演技にプレビュー専用の別画像/別時間を作らない。

### MotionTrigger（発動）

- `triggerId`, `eventKind`, `predicateId`：表示初回準備、一致する窓・実際の状態変化、認証済み実新着/受付、待機状態、コンテキスト等の型付き条件。条件不明なら見送り。イベント生産者・受理処理の責務は既存のまま（会話・通信・入力を演出待ちにしない）。
- `motionRef`：{motionId, standardVariant/legacyVariant?, directionSelector/parameterBinding?}。カスタム差を表す場合も時系列・素材をここに書かず、MotionDataのvariantを参照。文脈抽選は `candidates`（motionRefとweight等の行列）＋行動なしの選択肢を持てる。
- `eligibility/visibility`, `priority`, `coalesceKey`, `repeatSuppression`, `queueLifetimeMs`, `candidateWaitRangeMs`, `cooldown`：起動条件、古い要求の失効、集約や頻度。既存の共有上限4件/3秒・操作優先・OFF/メニュー・通常終了を上書きしない。イベントを複数回準備したこと自体では再生数や待機時間を変更しない。
- `handoffPolicy`：動作固有の一般yieldを使うのが既定。イベント固有の特別な許可は、参照先の**明示的な意味付きmarker**への制約として登録し、任意の絶対msやポーズ名の別分岐を増やさない。`postMotionRestMs` を使うときは正面休止がイベント固有か演技の一部か区別。 `shutdownMaxWaitMs` は終了時のイベント固有上限、全体期限より長くしない。
- `retarget/stopPolicy`：方向の更新、入力保持/ドラッグ/OFF、表示消失、終了、既存保留規則を型として選ぶ。演技データにこれらの通信/窓イベントを埋め込まない。
- `prewarmPolicy`：事前準備が必要なMotionDataを起動条件から必要な時点で準備。その時間を演技の露出に使わない。実際の窓操作や受理を遅延させない。

### Runtime instance（正本と別）

- 状態観測 → 条件付きTrigger選択（見送り可）→ MotionRef解決 → 共通再生器に `PlayRequest`。要求ID、TriggerId、MotionId/variant、方向等の解決済み値、観測時刻、期限/優先；同じ要求の再送で時刻を更新しない。
- 実際に再生開始したInstanceだけが開始時刻、現在の区間/セル/graphノード、経過、停止・hold・再開、保護、終端を持つ。素材・時間の定義は不変。描画は `MotionFrame` を受け取るだけで発火・優先を判断しない。
- 見送り、遅れ、素材欠落は既存の安全な静止/失効で処理。プレビューも同じFrame生成器を使い、実際の会話/窓/終了/権限やキューへ触れない。

## 4. 実例（bow：多対一）

本人指定により標準起動礼と標準閉窓礼は同一演技の正本を使う。以下は仕様例であり、ユーザー向け時刻の変更を別途一般化する指示ではない。起動礼の襟修正版6セル、0→1→2→3→2→4→5、60/65/75/600/65/85/70ms=1020ms、30ms nominal。旧customそれぞれの姿勢・鍵・時間が違うためvariant（または独立したcustom MotionIdへの参照）で管理し、標準データへ混入しない。

~~~json
{
  "motionId": "bow",
  "standard": {
    "assetSetRef": "mascot.bow",
    "sequence": [
      {"cell":0,"ms":60},{"cell":1,"ms":65},{"cell":2,"ms":75},
      {"cell":3,"ms":600},{"cell":2,"ms":65},{"cell":4,"ms":85},{"cell":5,"ms":70}
    ],
    "end": "neutral", "yield": "after-sequence",
    "samplingMs": 30, "prewarm": "all-indexed-cells"
  },
  "legacyVariants": {
    "startup-pack": {"assetKey":"startup-bow","cells":[0,1,2],"sequenceMs":[200,600,220],"samplingMs":30},
    "close-pack": {"assetKey":"conversation-close","cells":[0,1,2],"sequenceMs":[115,400,120],"samplingMs":50}
  },
  "preview": {"key":"startup-bow","aliases":["conversation-close"]}
}
~~~

~~~json
[
  {
    "triggerId":"app.initial-ready",
    "predicate":"initialized-and-first-painted-once",
    "motionRef":{"motionId":"bow","legacyVariant":"startup-pack"},
    "postMotionRestMs":0,
    "shutdownMaxWaitMs":710
  },
  {
    "triggerId":"conversation.mascot.closed",
    "predicate":"mascot-click-and-visible-to-hidden",
    "motionRef":{"motionId":"bow","legacyVariant":"close-pack"},
    "postMotionRestMs":500,
    "shutdownMaxWaitMs":450
  }
]
~~~

起動礼はアプリ初期化と初回描画の一回性、閉窓礼は実キャラクタークリックでの閉鎖・保留の可視状態整合を守る。標準演技1020msを一つの正本に持ち、閉窓にのみイベント固有の500ms正面休止を付与すれば全体1520ms（単発はいずれも同一1020ms）。旧custom閉窓は従来635+500ms。標準の開始条件/前準備と終了上限は別。旧キー conversation-close を単発aliasとして互換維持する場合、カタログで起動用/閉窓用に同じ演技を二重管理しない。

M124の早期閉も同じ分離に従う。M124窓側注意→本人へ戻る→胸元のモーションに、本人へ戻った「未開始挨拶を省略可能な境界」を名前付きmarkerとして定義する（設計初稿の先行版では380ms／一般yield980ms）。M124受入済みmain 6e78966755c0e97dd582b7bd3f252b43012bc86b の実定義では疑問保持終点420ms、眼復帰・挨拶開始520ms、一般yield1300ms。発動側はこれらを意味markerで参照し、値を複写しない。疑問保持中の明示閉は残り保持のみを省き100msの眼復帰を再生し、復帰中は残り時間、挨拶開始後は一般yieldを待つ。実イベントは正面休止500ms、旧customは635ms＋500ms。閉窓Triggerの限定handoffは、標準peekがこのmarker前の時点で実際に閉じられたという観測を要求に保存し、同じ閉窓が次の適格要求かつ閉じたままならmarkerで現在採用済みの閉窓礼へ渡す（共通bow採用後はそのMotionRef）。再開で古い要求を破棄、入力holdで時計停止、先着要求を並べ替えず、すでに胸元開始・custom・ほかのイベントにはこの例外を広げない。Trigger定義へM124素材キーや再生時間値をコピーしない。実装する際は現行の受入済み限定条件と一致する試験を置く。

## 5. 動的経路・資産共有・互換

- 方向追従lookのグラフはMotionData。Triggerが現在方向/対象の型付き引数を渡し、Frameの更新で直前表示姿勢を失わずに計画を更新する。reviewは同じ下向きのpose/assetSetと遷移戦略を参照して有限800msの別演技（既候補aa6e370b）とし、送信受付Triggerを別に管理する。方向追従の可変時間と受理の固定時間を同一と偽らない。旧customのキー/進捗/50msはvariant側の正本保持。
- M108巻物Readerの六atlas・姿勢グラフ/許可遷移と露出、収納の経路はMotionData。認証済みReaderの実処理観測、期限、他イベント優先をTriggerで管理。書く・術式はプレビューの合法経路であって自動起動根拠を作らない。動的な姿勢切替で未提示セルを飛び越えず、既存の収納/入力優先を維持。M33の保留指示はTriggerの有効状態で管理し、明示単発/素材を消さない。
- 通常/未読/二度瞬きは共通の目元素材・瞬きsequence、未読の静止胴/二度目の緩急はvariantまたは独立組合せ。すでにFarewell/Shutdownは同一演技を共有している。M09の受入旧設計（8a388a17:E03）は開窓の大きな手振りと閉じる小さな手振り（胸の脇・手首だけ一度）を区別しているので、本人が差を撤廃と明示しない限りwave/farewellを同じ演技と偽らない。必要であれば将来共通部位の資源を参照させる。
- 左右の絵は同一タイムライン/方向別variantを参照するが、非対称な描き分けを鏡像で代えない。通常正面など完全同一のセルはAssetSetRefを共有可能。固定23177f9の全LocalActions原寸比較ではwave7/jump7（上余白除く）/通常正面のみRGBA完全一致。末尾正面の共有は資源台帳の課題で、演技の保護時間を消す話ではない。
- 既存カスタムパックのmanifest・キー・alias・未定義の静止fallbackを維持。標準の改作をカスタムに自動適用しない。プレビューは既存英語キーを互換aliasとして受け付け、英語キー/日本語名/実用途の対応を同時更新。単発は動作選択なしの静止前後時間を持つ独立入口で、本番会話DBや購読、入力、通知、抽選/クールダウン状態を変更しない。

## 6. 段階実装・検査・受入

1. 既存実演技は現在の固定版を各担当の独立候補として保全。全MotionId/TriggerId/AssetSetId/variant/previewの独立期待表と、発動イベント・現在の参照・実時間・共通/独立の根拠を先に棚卸し。M126先行共通bowの実装結果は限定例として利用し、その候補だけで全体完了にしない。
2. 型付き旧定義をモーション/起動の二正本へ移し、旧再生器に読み取りadapterを接続。小さい有限動作（bow、wave、jump、farewell、peek、tilt）から実装。起動側は参照を解決し、動作側の時間を複写しない。各移行単位で旧/新の発動/露出/境界を差分比較。本人が同じ演技にすると明示した変更は別承認差分として扱う。
3. rest・瞬き・未読・思案・通常待機候補などへ広げ、次に動的look/review、Readerグラフ。既存の描画プリミティブや利用者が受入済みの動きの軌跡は変えない。MotionIdとTriggerIdの分類を完了した項目から旧混在レコードを除去し、同じIDを二つの正本から読む期間を作らない。
4. 素材参照・preview/別イベントの重複整理と回帰。JSONへ移す場合は同一の型・schemaVersionを持ち、同時に旧C#データを除去。異常時は既存の安全な静止・停止へ、権限や環境設定を変更しない。旧カスタムパックやCLI互換は最後まで保つ。
5. 固定版の全Core・Windows対象ビルドおよび同梱資産/定義の独立走査、必要な実Windowsの受入を行う。見え方・発動条件を書き換えていない部分の利用者再確認は一律に求めず、影響した差分のみ区別して報告する。

### 受入条件

- **正本の整合**：全参照（素材・セル・variant・条件・graph・preview/alias・MotionRef）の解決性、有効ID重複なし、意図して共有する複数Triggerが同一MotionData参照、同一の演技を別IDに言い換えて二重登録しない、独立の演技差は理由を持つ。全標準/旧customの期待集合を製品定義から生成し直さず検査。欠落、余分、別IDへの偽装、同一IDの重複、存在しないMotionId/variant/marker/asset/セル、意図しない重複素材を負対照で検出。許容する完全同一静止セルや方向別変種を区別する。
- **動作時間と再生**：全位相、露出/順序/周期、自然yield/終端、標準/customのsample cadence・prewarm、遅れた描画と中断、グラフの合法遷移/収納経路を独立期待で照合。不正時間・境界欠落、循環のyield欠落、経路逆・セル欠落・過渡コマ飛びの負対照。
- **発動と制御**：全Triggerの正負条件、一回性、表示/入力/到着/メニュー/未読/待機/Reader/停止、抑止・集約・期限・優先、候補不足/見送り、M33保留。起動待ちの数値変更で別の演技の時間やassetが変わらず、演技時間変更で別Triggerの条件が変わらないこと。M124早期閉・再開・短い保持とM53通常の保護、終了期限、既存カスタムの互換を確認。
- **プレビューと成果物**：正本との同一MotionId/variant/時間/画素・旧キーalias、一回再生と正面前後、通常アプリやDB/購読に副作用なし。全Core・Windows対象Release、独立原寸/標準表示・実順序/時間の検品、実WPF/本人の評価を分離する。新しい演技/規則を追加するたびに期待集合を更新し、欠落/重複の負対照が通るなら実装を完了扱いしない。

管理判断：これはM126の作画そのものでも、受入済みM21/M53の再開でもなく、データ正本と参照のアーキテクチャの改修で全既存動作に影響するため独立マイルストーンが妥当。[M128](../milestones/M128.md) として登録。今回の管理変更は設計文書のみで、製品コードは未変更・全体実装は未着手。


現行mainの期待集合・Trigger/Runtime境界・候補採否の保全・移行単位・独立負対照は [M128着手前棚卸し](../milestones/M128.md#2026-12-31-着手前棚卸し移行計画) を参照。現行mainへの実装反映はまだ行わない。依存候補を同時採用と解釈しない。

## 7. M128六単位の実装正本（固定候補）

全体実装の固定製品・検査SHAは `90381f614f1509eb7e84a3d186689f350fcd14d4`。物理データは既存C#型のまま保守し、二重のJSON正本を追加しない。

- `MotionCatalog.cs`：MotionId / MotionRef、26 MotionData、素材キー・variant・演技時間・意味marker・waiting/look strategy、Readerの32cell共有graph、preview binding、MotionAssetsの物理参照。
- `MotionTriggerCatalog.cs`：MotionTriggerId、23 TriggerからMotionRef、可視/集約/休止/終了上限/早期handoff・targetの入場条件・Readerのpolicy、canonical pose選択と互換aliasのTrigger参照。
- `MotionIdleCatalog.cs`：待機候補、重み、無動作、待機とcooldown。
- `CharacterReactionState.cs` / `WorkActivityPlayback.cs`：実イベント・キュー・外部観測・再生中の解決参照と時計、優先/中断/終端。共通schedulerの入力保護・expireは演技データに入れない。
- `MotionActivationCatalog` の派生viewはTrigger/Dataを参照するのみ。旧混在レコードや重複authoring mapはなく、M124の既存preview/本番休止の派生timelineだけを生成。プレビューはData bindingから作成し閲覧専用を本番に登録しない。
- `MotionAssets` の物理キーと、local/Reader atlasの正本を実renderer・独立検査が参照。24の動作用物理PNGは全byte維持。旧packの任意ファイル自体は既存pack loaderに任せ、標準画像に差し替えない。連続lookは既採用の四方向最小登録と旧custom16方向のまま（aa6e370bの候補経路は不採用）。M33の自動混乱は未登録のまま保留。

検証方法・全結果は[M128](../milestones/M128.md#単位6-最終参照整理実装固定検証完了main統合前)と[独立検査](../../tests/MotionCatalogVerification/README.md)。既存受入witnessは全byte一致し、製品Assets無変更。main統合・ネイティブWindows実行は別の受入境界。
