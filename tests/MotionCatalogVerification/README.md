# Motion catalog independent baseline

非製品の検査専用コンソール。通常のsolution・Core・WindowsLayoutのプロジェクトには追加しない。
設計・期待の根拠は [M128棚卸し](../../docs/milestones/M128.md)、M21/M41/M53/M124 と固定 main `596bfe0e4d5682a992de90da403d8abda9b51ebc` tree `1a63dac85906290b1847fe76aadd3a2bb85e2d07` の製品ソース。
前記固定から手動確認した型付き Expected.cs を独立オラクルとして登録。製品定義を読み取って期待集合を自動生成することはない。
Program.cs は実製品に対応したCore DLLの実型、CLI parser、イベント入口と、WPF対象ビルドで生成した実 .g.resources を読み取り、その結果を期待に照合する。将来の型移行時には観測adapterのみを実型に合わせ、期待の変更は採用された独立仕様変更を示す差分として別途レビューする。

## 再現

手元の別の作業ツリーに対象 main の固定版を取得し、Git上で指定されたSDKを使ってビルドする。以下はLinuxの検査例。製品コードやユーザ設定の書込みは不要。

```sh
# TARGET is the clean fixed Git checkout, TOOLS is this verification checkout
dotnet build "$TARGET/tests/HagoromoChan.Tests/HagoromoChan.Tests.csproj" -c Release
dotnet "$TARGET/tests/HagoromoChan.Tests/bin/Release/net10.0/HagoromoChan.Tests.dll"
dotnet build "$TARGET/tests/HagoromoChan.WindowsLayoutChecks/HagoromoChan.WindowsLayoutChecks.csproj" -c Release -p:EnableWindowsTargeting=true
dotnet build "$TOOLS/tests/MotionCatalogVerification/MotionCatalogVerification.csproj" -c Release
dotnet "$TOOLS/tests/MotionCatalogVerification/bin/Release/net10.0/MotionCatalogVerification.dll" \
  "$TARGET/tests/HagoromoChan.Tests/bin/Release/net10.0/HagoromoChan.Tests.dll" \
  "$TARGET/src/HagoromoChan.Desktop/obj/Release/net10.0-windows/HagoromoChan.Desktop.g.resources" \
  "$TARGET/src/HagoromoChan.Desktop/Assets" > observed.json
cmp observed.json "$TOOLS/tests/MotionCatalogVerification/baseline-596bfe0.json"
```

比較JSONのruntimeWitnessは実際の各入口Sample全13 Frameプロパティの観測順を保持したハッシュ。比較JSONは実反射からの観測証拠であり、独立期待表の代替ではない。基準のsha256は `a7f6074c2e65071b9cdf8534442325e059f5a670dbf0ea4f6efd62837c3794bc`（LF）。同じ時間・出力で再生成し、定義/preview/埋込の差を見つける。基準到達以前の改修はmainに反映済みの範囲だけを測る。その後のM126/M108採用で意図した差分がある場合は、旧JSONを保全し、別の固定版の期待表の変更理由と新JSONを明示。M128の移行差分と混同しない。

## 現在の検証範囲

- 20 Pose全件の標準・旧custom timeline、repeat二周までと有限終端前後の各ms、133,924点。各点のセル/休止/yield/progress/PhaseTime及び境界を跨ぐCanYieldBetween、定義の素材キー・variant・優先欄・終了上限・alias。Farewell/Shutdown同一オブジェクト、Wave/Farewell相異。
- 30 Preview全件の実parserとbindingの参照同一性、全previewの区間・窓側/視線引数・前後padding（既存Coreで不正CLI等も検査）。
- 16埋込PNG（local 8、Reader 6、基礎姿勢/半閉眼2）の完全byte一致・width/height/個数、旧packキーalias厳密集合。
- 有限12入口（左右二種含む）標準/customで22,025フレーム。背景静止/idle/unread/thinking/direct look、方向再選択、通常抽選5種・無動作/利用不能・未読blink、短押し、抑止開窓、M124早期閉/再開、終了上限を実state入口で代表境界検査。さらにReaderの実観測と収納、32セル露出・yield・両単発の全位相。合計840,321 assertions。
- 固定main Core134/134、Windows-target Desk/Layout Release各0警告0エラー。旧packはCoreのcustom flag・旧時間/aliasまで検査、実packファイルのWPF decode/16方向実画像・Windows描画/実入力・M33保留候補は現環境では未確認。既存WindowsLayoutコンパイルは合格だが、ネイティブ実行と同じではない。

## 負の対照

旧基準の単位0で実行済み：Wave 601 vs 600、早期閉399ms cell0 vs 2、左右atlas同寸法置換のbyte差を各々非ゼロ終了で検出、元ソース復元済み。製品正本を書き換えない。別の未公開一時worktreeで実製品ソースのWave 600→601ms・早期閉判定の無効化をそれぞれコンパイルして検査が失敗するか確認し、手元を復元する。同寸法の左右atlasコピー置換でも検出する。誤期待値を自分で書き換えるだけの負対照にしない。

旧 `baseline-6e789667.json` は単位0固定26ce5d75145094009691b7ae77f6821e6b09491e の独立期待/observerで再現できる歴史資料として保全する。この版は受入済みM126とM108 Reader限定だけを取り込む最新基準。定義Witness変更はStartupBow・ConversationClose、新規WorkActivityのみ。preview変更はcloseと新規Reader二つだけ。旧local7資源は全byte同一、旧close物理重複を除去して新共有bow、基礎姿勢の旧方向最小登録、半閉眼、Reader6atlasのみ採用。

## 最終M128の追加検査

固定 `90381f614f1509eb7e84a3d186689f350fcd14d4` では旧Motionsの代わりにMotionActivationCatalog.Canonicalの実解決viewを観測する。期待表・既存witness・840321 assertionsは変更せず、全byte一致を確認済み。新規MotionAssetsについては別の照合として24/24物理素材を実compiled resource・独立期待名・native bytesと照合し、標準出力JSON/既存countを変えない（stderrに結果を出す）。Coreに全Data/Trigger参照・1024 Reader経路・旧定義除去・asset/variant/alias検査を追加済み。追加8負対照（7製品source、1実物理埋込欠落）は[M128単位6](../../docs/milestones/M128.md)参照。Windowsネイティブ検査は別途 `scripts/Test.ps1`（引数なし）で行う。
