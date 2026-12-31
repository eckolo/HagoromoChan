# 会話窓を閉じる小会釈の連続性改善（未受入）

2026-12-31 JST。起動礼の襟補修固定 `03be6aa79014abc1d7aaa88f5a221d50a9d6db44` から分離。従来の製品3セルを [source.png](source.png) にバイト保全（従来候補の sprite.png とは異なる。実製品SHA256 8f229c159a5e14c31b0b8fc96b88c96fc830c747a26f33cb7d994865eecb45a9）。起動礼の絵を流用しない。

元の小会釈は頭頂11→13→19→12→11、顔中心は通常145.97に対して147.46→149.03→147.01と右へずれて正面へ戻る。衣装色・線は首、顎、襟が一体で動く意図を保つ。初稿では頭部だけを切り出す襟登録が細い透明接合線を生むため不採用。旧原画の頭・首・上襟を一つの局所登録単位とし、各顔中心を合わせる。既存半閉眼の原画を垂直3pxだけ移動した途中セルを追加（画素伸縮、半透明の前後コマ混合、新規全面作画なし）。下部衣装と足は元立ち絵固定、肩布下端のみ4pxの空間的な登録境界。旧頂点y19の8pxの浅い礼を維持。起動礼の32px沈みとは区別。

| 位相 | セル | ms | 頭頂y | 顔中心x |
|---|---:|---:|---:|---:|
| 半閉眼・入り |0|60|13|145.53|
| 小さく前屈 |1|60|16|145.63|
| 閉眼・頂点 |2|390|19|146.08|
| 起き始め・半閉眼 |1|65|16|145.63|
| 開眼・戻り |3|60|12|145.16|

描画合計635msと後続500ms正面静止、クリック発動、割込みと正常終了450ms上限を維持。標準4セル・30ms nominal cadence、全露出60ms以上。キャラクタークリックで実際に閉じた場合のみアトラスとDrawingを時計開始前に準備。custom3セルは既存115/400/120ms＋500ms。単発 `conversation-close` は既存635msのまま。

[原寸APNG](playback-native.png)・[暗APNG](playback-260-dark.png)・[明APNG](playback-260-light.png)・[標準暗全位相](compare-260-dark.png)・[標準明全位相](compare-260-light.png)・[実測](verification.json)。原画SHA及び再生成全画素一致、頭頂の隣接差最大4px、頭外縁幅233～235、顔中心通常から1px未満、襟内部alpha<230は全0、y222以降衣装・足RGBA一致。顔・襟内部は旧原画登録座標との3独立パッチ比較で最大差2（空間合成丸め）。欠落、順序、穴、色、金線位置、顔色、足、横ずれの負対照8件検出。原寸/明暗標準APNG各7フレーム全画素と露出完全復号。Cloud初期化前後で製品atlas SHA256 `47dad59e6938faac85170e927add7ae27ffaba35748cf1d6153a2a3c35ec3124` が一致。標準明暗・原寸全時系列目視済み。Linux SDK10.0.100 Core129/129、Desktop/WindowsLayoutChecks Windows対象各0警告0エラー。実Windowsネイティブ描画と本人実時間視認は未実施。main未統合。

再生成 `python artwork-review/conversation-close/continuity/register.py`、製品アトラス照合・再生確認 `python artwork-review/conversation-close/continuity/verify.py`。Pillow再構成はWPF描画とは別。
