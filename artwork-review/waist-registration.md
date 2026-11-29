# 腰と足の固定を確認した作画

ここでは初回の腰修正時の結果を記録している。当時の画像は[固定した素材一式](https://github.com/eckolo/HagoromoChan/tree/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review)から参照できる。その後の会話窓の開閉は[現在の比較と再生見本](README.md)を参照。

固定版 [`b62cbc48`](https://github.com/eckolo/HagoromoChan/commit/b62cbc48fb79cefbe82e04f2ed948df099a92d02) の製品用6シートを、同じ正面の静止セルに重ねた。会話窓を閉じる会釈と、会話窓が開く側をのぞく左右の絵を修正した。起動のお辞儀と右クリック用の左右首かしげは、固定版のままで腰から下が一致した。

## 静止基準と腰アンカー

基準は [reference-neutral.png](conversation-open/reference-neutral.png)（Git blob `802220f89a40e9ce58d775e6e8281545393de11e`）。同梱 `MascotReactions.png` 左上の288×368 pxセルを原寸で切り出した画像。左上が原点で、画面右が +x、下が +y。全コマを同じ座標に置いた。検品時の再センタリング・拡縮は行っていない。[静止セルと採寸点](waist-landmarks.png)

**腰アンカーは `(146,258)`**。帯が終わり前身頃が始まる中央を採った。帯の金の上辺は浅い弧で、中央付近の最上部は `y=223`。上辺の左右の目安は `(121,230)` と `(173,229)`、右の金の結び目の中心は `(166,242)`。前身頃の左右境界は `y=258` でおよそ `x=120,175`、`y=280` で `x=116,179`、`y=320` で `x=111,187`。見えている金縁・紺地の境をたどった。足アンカーは `(144,360)`。

| 正面で照合した部分 | 矩形（x, y, 幅, 高さ） | 画素数／セル |
| --- | --- | ---: |
| 帯上端から帯下・腰アンカーまで | 118, 222, 58, 37 | 2,146 |
| 金の結び目と下がる房 | 151, 226, 31, 53 | 1,643 |
| 腰から下の前身頃の左境界 | 111, 250, 12, 59 | 708 |
| 同じく右境界 | 173, 250, 14, 59 | 826 |
| 骨盤周辺から裾までの前身頃 | 110, 257, 79, 71 | 5,609 |
| 両足と草履 | 109, 326, 71, 35 | 2,485 |

各矩形でRGBA4値を比較した。さらに帯上端の1 px上 `y=222` からキャンバス下端までの**全幅42,048画素**を検査し、帯の上端から足裏まで `y=223…359` の137行で、各行の不透明度128/255以上の左端・右端を別々に比較した。袖・羽衣を含む外形と、上表の衣装内側の境界の両方を検査している。足裏は18コマとも `y=359`。

## 比較結果

各欄は入り / 頂点 / 戻り。原寸の重ね比較は通常静止の輪郭だけが出た箇所が青緑、比較側だけが出た箇所が赤。輝度と輪郭が重なると灰色になる。アルファを含む完全一致の判定には別途RGBA値を使った。

| 修正した動作 | 固定版の帯で異なる画素数 | 固定版の腰以下の全幅で異なる画素数 | 固定版の左右いずれかの輪郭が違う行数 | 修正後の同じ3検査 |
| --- | --- | --- | --- | --- |
| 会話窓を閉じる会釈 | 2146 / 2146 / 2146 | 22618 / 22409 / 22724 | 131 / 129 / 129 | 全コマ0 |
| 会話窓を開く・画面左へのぞく | 2146 / 2146 / 2146 | 22277 / 22844 / 22379 | 136 / 137 / 137 | 全コマ0 |
| 会話窓を開く・画面右へのぞく | 2146 / 2146 / 2146 | 22379 / 22380 / 22417 | 133 / 137 / 134 | 全コマ0 |

RGBAの不一致数には色・線の描き直しも含む。外形がずれた箇所は左右端の比較で確かめた。修正後は3動作9コマの全判定矩形でもRGBA差が0画素、左右端の最大変位は0 px。

- 起動のお辞儀と右クリック左右の首かしげは、固定版の同梱PNGを直接比較した。合計9コマで全判定矩形・全幅が最初からRGBA完全一致。137行の左右端も全コマで変位0 px。この3シートは交換対象外。[3動作・全9コマの原寸重ね比較](waist-unchanged-native.png)（上からお辞儀、左首かしげ、右首かしげ）
- 閉じる会釈は伏し目と閉眼を残し、襟から帯にかけて通常静止の胴体に合わせた。不透明度128以上の頭頂は通常 `y=11`、会釈の頂点 `y=19`、起動のお辞儀の頂点 `y=47`。沈みはそれぞれ8 px・36 px。
- のぞき込みは既存の左右の顔・視線と髪の作画を使い、首から帯までの襟と肩布をのぞく側に合わせた。両手と下の袖は静止セルの位置。上げていた片手も描くと手が3つ見えるため、この候補は両手を下ろす姿勢とした。顔を含む x=38…247、y=108…163 の範囲は左右各3コマとも固定版とRGBA完全一致。髪飾りは画面左、帯の飾りは画面右。

## 受け渡し

各スプライトは864×368 px。切り出しは左から `(0,0,288,368)`、`(288,0,288,368)`、`(576,0,288,368)`。通常 → 入り → 頂点 → 戻り → 通常。時間は固定版の同梱定義に合わせた。静止1秒は見本のループ用で、演出時間に含まない。

| 動作 | Git blob SHA とアセット | 入り / 頂点 / 戻り（ms） |
| --- | --- | --- |
| 起動のお辞儀 | [`7c787505c3c4a09264d9ada5f7cf2787eede573b`](startup-bow/sprite.png) | 200 / 600 / 220 |
| 会話窓を閉じる会釈 | [`e06253524c52489d304af7b5bddfd7a2680bbc7a`](conversation-close/sprite.png) | 115 / 200 / 120 |
| 会話窓を開く・画面左へのぞく | [`146b07d89cb164b504c0403ee510570ac96f6f61`](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-left/sprite.png) | 115 / 210 / 120 |
| 会話窓を開く・画面右へのぞく | [`79a63ed9c4dae37000e99408099f7572ad890fb1`](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-right/sprite.png) | 115 / 210 / 120 |
| 右クリック・画面左へ首かしげ | [`433d5a6d9636b05f0c17d322fa5b8660bbb5dad7`](conversation-open/sprite.png) | 120 / 260 / 140 |
| 右クリック・画面右へ首かしげ | [`6bfe0c85ce033923951c51b20fb8c79d5c1593f6`](conversation-open/sprite-right.png) | 120 / 260 / 140 |

| 修正候補 | 通常からの原寸比較 | 帯から足先の重ね比較 | 260 DIP相当の明暗比較・再生 |
| --- | --- | --- | --- |
| 会話窓を閉じる会釈 | [全身・原寸](conversation-close/compare-native.png) | [上段が固定版／下段が修正版](conversation-close/waist-native.png) | [止め絵](conversation-close/compare-260.png) ・ [APNG](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/conversation-close/playback-260.png) |
| 会話窓を開く・画面左へのぞく | [全身・原寸](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-left/compare-native.png) | [上段が固定版／下段が修正版](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-left/waist-native.png) | [止め絵](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-left/compare-260.png) ・ [APNG](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-left/playback-260.png) |
| 会話窓を開く・画面右へのぞく | [全身・原寸](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-right/compare-native.png) | [上段が固定版／下段が修正版](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-right/waist-native.png) | [止め絵](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-right/compare-260.png) ・ [APNG](https://github.com/eckolo/HagoromoChan/blob/271e2147b786f6d5535ae5db8772c49230b1f2de/artwork-review/menu-peek-right/playback-260.png) |

原寸の全身比較は通常・入り・頂点・戻りの4枚。260 DIP相当の見本は96 DPIで1枠176×260 px、通常・入り・頂点・戻り・通常の5枚。作画と画像の検品まで。修正版の製品への差し替えとWindows実機での再生は未実施。
