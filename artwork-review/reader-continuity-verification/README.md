# Reader・既存モーション連続性の合同確認

M126独立最終146d8701...、M108独立最終8bfa0a24...、共通main6e789667...からの2親合成。M126の全28単発・22,259論理msとM108の新2単発・31,420論理msを、合同Coreアセンブリの実定義で独立親それぞれのセル・休止・切替可否・progress・用途・表示方向・時間と全点照合。Readerの40/81露出（12,320/19,100ms）は実製品から取得。実生成Windows .g.resourcesをResourceReaderで取得し、M126の全22キーにM108の六atlasを加えた全28のデータハッシュと完全一致。旧wave/jump/M124・custom・保留動作に差分なし。Reader実稼働では筆/術式を自動再生しない。

再現：3候補を別々にビルドし、付属Probe.csprojのRelease出力をそれぞれのCore Tests DLLとWindows Desktopの .g.resources に対して実行する。例えば `dotnet Probe.dll <Tests.dll> <Desktop.g.resources> <m126-preview.txt> <m126-resource.txt>` 。残りの接頭辞は m108 / joint。3組を同じディレクトリにまとめ `python compare.py <probe-output-directory>` のJSONを verification.json と照合する（Windows実画面のピクセル照合ではなく、実コンパイル済み定義・生リソースの比較）。

追加合同Core回帰：実StartupBowの保護中にReader証拠が継続しても割り込まず、完了時刻に初めてReader開始。Reader稼働中の明示閉窓は直ちに共通礼の0セル、30ms/1520msを選び既存の各露出・閉窓だけの正面休止へ移る（同一操作を再発火しない）。M108の認可/actor失効・鮮度・閾値・短時間未発火、M126の共通礼・半閉眼・最小look・M124の開窓4セルと早期閉窓は個別回帰をそれぞれ維持。

固定前の合同候補：Core134/134、Windows Desktop/Layout/Launcher Release各0警告0エラー、合同境界1/1。実Windows/WPF実行と本人採用は未確認。本人確認対象はM126の共通礼（起動/キャラクタクリック閉窓の頭・襟）、半閉眼（通常/二度/未読）、最小look/review。M108の巻物外観は既受入、再確認対象にしない。短い初回一覧・履歴同期で実発火しないのは正常で、負荷を人工的に起こす操作は求めない。M108の一般Dot/Workの作業通知・筆/術式の自動発動、M33保留は別残件。mainに統合する版ではない。
