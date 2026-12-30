# M108 全身協調作画の再設計候補（未受入）

12/30の本人指摘に伴う新規作画と実製品候補。従来の固定矩形方式は過去の手法として親フォルダに残すが、現在の候補では使用しない。共通制作規約は [animation-authoring](../../../docs/operations/animation-authoring.md) を参照。

## 作画
- 通常正面セルは変更せず、元の冠・髪飾り・頭身・鶴/波柄・配色を人物のモデルとして用いる。新規キー及び中割りを頭部と衣装/腕/袖/巻物の実原画に分離。全身を一枚ずつ生成して頭身のばらつきが出た初稿は不採用。
- 採用原画は `draft-head-only.png`、`draft-pitch-blink.png`、`draft-body-takeout.png`、`draft-body-bridges.png`、`draft-body-reading.png`、`draft-body-gestures.png`、`draft-body-spell-bridge.png`。ファイル名には探索中の draft を残している。ほかの draft 原画は製品に使っていない。シート単位の統一縮尺、足の接地支点、首の支点と胴の傾き、各セルの手・紙の前後関係を調整し、都合のよい頭部サイズへの個別伸縮は行わない。
- 袖を探す方向への身体・顔の回転、取り出し/軸を中央に戻す/半開き/展開、読む際の前傾、視線の左右移行と復帰、考える際の頭・胴・手の連動を別原画にした。瞬きだけは読書中の動作として頭身と胴を維持する。
- 視聴者側の紙面は裏側、手/筆の先は原則隠れる。片手保持中は自由側軸の支持術式が継続し、両手保持に戻って消える。点指、筆の取り出し・接触・筆運び・収納、術式形成・消散を同じ共通保持経路で乗り換える。実使用の根拠がある動作は従来どおりReaderのみ。筆/術式はプレビュー限定。

## 現候補と検証
製品の六atlas、通常正面を含め32セル。旧27追加セルを置換、橋渡し4セル (28:軸を中央へ、29–30:左右を一瞥する途中、31:術式へ腕を上げる途中) を追加。共通選択器、待機時間、Readerの起動根拠には手を加えない。
- [明背景260高](production-candidate/rig-contact-260-light.jpg)・[暗背景260高](production-candidate/rig-contact-260-dark.jpg)・[版と画像ハッシュ](production-candidate/manifest.json)
- コンパイル済みCoreから抽出した [製品時間](product-timing.json)：work-research 40コマ/10740ms、work-transitions 81コマ/16740ms。各時系列を530×780標準描画の260高相当にPillowで再現し、明暗APNGの121コマ全てを画素・時間一致で復号確認。時系列コンタクトで前後関係を目視した。APNGは実行時に生成可能、WPFネイティブ再生または人間による実時間動画再生の確認済みとは扱わない。
- [独立幾何結果](production-candidate/candidate-review.json)：頭部外形範囲、重心の隣接飛び、足の着地、自由軸の支持、意図した胴/顔の変化・瞬き局所差を検査。負対照の頭の急移動・足の不連続・支持消失を検出。これらは目視に代わるものではない。
- Core 138/138、Desktop/WindowsLayoutChecks Windows対象Release各0警告0エラー。Windows実機/ネイティブ描画検査は未実行。最終的な動きの自然さ評価、受入・main統合は未実施。

## 再現
Python 3、Pillow、NumPy、SciPy。repo上で `python artwork-review/m108-work-activity/pose-to-pose/assemble.py` を実行すると採用原画からレビュー用六atlasと各レイヤー/各セル/原寸画像を生成（製品ディレクトリには書かない）。製品atlasと保存済みmanifestの照合及び製品時間の検証は `python artwork-review/m108-work-activity/pose-to-pose/review-candidate.py`。生成したAPNGとコンタクトは同じ production-candidate 以下。時間抽出は `../product-path-review/extract-product-timing.cs` とコンパイル済み `HagoromoChan.Tests.dll` を使用。製品候補の判定はこのフォルダを参照する。


## 18:51 本人指摘に対する注視対象補正（別候補、未受入）

全身協調作画自体は「かなり良くなった」との評価。対象から外れる視線のみ見直し、既存全身モデル・衣装・手・巻物・支持・露出・経路は維持する。視線は、袖/取り出す軸、展開中の紙面、読書中の紙面左→中→右、指先/筆先と紙面の接点、形成・保持・消散する術式へ向ける。意図した上向きの一瞥・思案・瞬きは例外で旧版画素を維持。右の紙面を見る際の顔を前傾方向に戻し、左/右の橋渡しは頭より先に目が移るように作画。筆を持ち上げる/紙へ触れる/術式を出す際の顔方向も対象へ調整する。

- [修正前後の注視対象比較1](production-candidate/gaze-targets-01.jpg) / [2](production-candidate/gaze-targets-02.jpg) / [3](production-candidate/gaze-targets-03.jpg) / [4](production-candidate/gaze-targets-04.jpg)
- [紙面を追う前後位相](production-candidate/gaze-sequence.jpg)（水色は作者が設定した注視対象。眼光線を幾何計算した図ではない）
- [注視対象・差分検査](production-candidate/gaze-review.json) / [再現可能な眼レイヤーと注視対象の定義](gaze_targets.py) / [検査コード](review-gaze.py)

虹彩が小さく見える大きな移動の初稿は採用せず、顔を対象へ向けることと、既存虹彩・瞳孔・ハイライトをまとめて小さく移動させる原画編集を併用。通常立ち絵と既存の32セル/六atlas・タイムラインを維持。旧全身候補に対し、6セルは顔方向も変更、22セルは目元のみ変更、上向き一瞥・瞬き・思案極点の3セルは不変。全部位一般の固定条件ではなく今回修正の範囲確認としてy=219以降の画素が全コマ一致することを独立照合した。注視先の誤設定を負対照で検出し、原寸比較・標準260表示で時系列検品、APNG121コマの完全復号・露出照合を再実行。WPFネイティブ実行、人による実時間動画再生の実見、本人実機確認は未実施。

再生成した候補で公式SDK10.0.405（SHA512一致）を復元しCore138/138成功、Desktop/WindowsLayoutChecksのWindows対象Release各0警告0エラー。ビルドされたCoreから抽出した製品時間は既存JSONとbyte一致。クラウド初期化を挟んだが正本の原画・補正コードから再生成し、製品画像とのhash一致を確認。
