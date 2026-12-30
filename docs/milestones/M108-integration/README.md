# M108 独立統合準備（M33受入後）

本資料は製品差分ではなく、M108を他IDの成果や履歴を混入させずに統合するための準備。main固定版は 5d6a7740a5bdc39ff720b2f1c98b77582f1a8823、tree 26cde7f11556063909b6533243e9fc2778350742。実機確認用のM108頭部修正版 a8d85d1db4f80dc1f1cccbd501b2c394d3c8f7a3（tree 0ad9cc18a72d20a9530dbfeef16560788d683066）は保全する。旧混在枝に書き戻さない。

## なぜ単独製品候補への移植を今行わないか

M108登録定義はM33の共通状態・状況選択・見送り・優先制御、M21/M53の共通再生を使い、作業種別ごとの例外を乱立させないと明記。M33の残作業はM108の着手・作画・証拠取得自体の機械的な前提ではないが、AC-04の共通競合・選択を含む製品統合には共有選択器が必要。5d6a774にはContextualReactionSelectionがなく、M108のために別の選択器を作るのは二重化と仕様後退となる。M33受入・独立main統合を待ち、そのmainにM108固有の変更だけを載せる。M108の頭部修正単発見本と合同検査はa8d85d1の差分を使用して継続できる。M33が未承認のままM108をmainへ統合しない。

旧履歴：f7f8f1c（M108作画）→ e0d82b1（M33候補取り込み）→ c9e6765（M108実装）→ c4946ce/2e9caf9（M33推論境界取り込み、Reader結合）→ 72c9ef3（巻物遮蔽/片手支持）→ ea885e2（単発一覧の用途固定）→ a8d85d1（頭部固定）。e0d、c494、2e9のマージをそのままmainへ取り込むとM33の未受入資産・選択・検査が混入する。主枝からM108独立の正しい祖先を作り直す。

## 前段：ソースパッチと固定資産

- `front-source.patch` はM108実装 c9e6765 の e0d82b1 に対する差分のうち、共有選択と周辺の7ファイル、全作画/レビュー、マイルストーン・説明文書を除いた23ファイル。旧候補からそのままの21パス、mainの記述・Compile項目を保持してM108追記のみを再適用した Assets/README.md と Core csproj の2パス。共有選択器に別実装を追加しない。最新main 5d6a774でgit apply --check、実適用、逆適用の検査成立。Relay/ContractsをReleaseでビルド済み（0警告、0エラー）。
- `exact-blobs.json` は最終a8d85d1にあるM108製品5 atlasと作画/QA/経路レビュー全36ファイルのパス・blob SHA（41パス）を固定。既存mainにないこのディレクトリだけを移植する。GitHub正本でblobの参照・読戻しを行い、a8d85d1を基準として完全一致を確認する。以前の版から再採番・再生成しない。
- M108本来のReader状態取得は既存Mailboxで正規に受領した初回一覧/明示履歴のCPU照合に限定した認可済みローカル証拠。UI待機推測・遠隔作業内容・承認待ちを取得しない。プレビュー用の書く/術式を通常稼働させない。
- 前段パッチはライブ選択接続とプレビュー登録・対象テストの正式登録を意図的に欠く。これだけではDesktop/Coreの完成製品としてビルド・受入不可。独立Reader証拠・Relayの前段だけ検査可能。M33側の成果やM122の変更は取り除かない。

## M33受入後の再構成手順

1. 最新mainのSHA/treeとM33の独立完了SHAをGitHubで確認。M108新しい枝はそのmain SHAから派生し、混在枝やa8d85d1を親にしない。作業コピーへ正本を取得し、`front-source.patch` の適用確認を行う。M33固有修正が既に触れた履歴入力やポーリングなどに競合が出れば、単純な全ファイル置換・強制適用ではなく新旧両方の差分を比較し、M33の実スクロール証拠とM108の `userInitiated` 区別を併存させる。
2. `exact-blobs.json` の41パスを最終候補のblobそのままで移植。とりわけ頭部登録差分のonehand/reading、先行遮蔽・支持のmagic/writing、製品全5atlasとレビューを取り違えない。M108のドキュメントはa8d85d1からM108固有項目を継承。過去の混在検証はその時点の記録として残し、再構成版の検証結果を混同しない。
3. 共有7パスはM33受入後のコードを基礎に、以下のM108限定箇所を再適用する。判断関数の二重化、M33コードの丸ごと旧版上書きは禁止。c9e6765の `git show` と、c4946ce/2e9caf9 の `git show --cc` がReader結合の差分原本。a8d85d1の最終コードと照合して全M108固有入口を保全する。
   - CharacterReactionState.cs：WorkActivity列挙/定義、work-research/work-transitions登録、WorkActivityPlayback、ObserveReaderActivity、WorkArtworkAvailable、EndWork、Hold/Drag/終了/OFFの中断、_directCursor、実証拠期限と安全ストウ。Advance の共通候補評価でReaderResearchを優先し、見送りで下位Confusionを誤選択しない。M33の新しい実スクロール/未読/操作判定を保存。実入力・未読・メニュー・有限動作・直接カーソル優先、期限/権限/欠落の最終照合を保つ。M33の共通推論IF/時間予算・非同期取消・個別/共有cooldownをそのまま使用する。M33の旧条件へ戻さない。
   - ContextualReactionSelection.cs：既存のContextualReactionKindへReaderResearchだけ追加。ObserveReaderActivity、IsReaderCurrent、ProposeReader、TryStartReader、既存ResetにReader消去。e0→c9のM108差分に、c494/2e9の候補の意味feature・予算/絶対期限/取消に関するReader固有結合のみ適用。Confusionの既存意味と版/時間条件を変更しない。
   - MainWindow.Reactions.cs：既存のカーソル観測に直接/受動区別を付け、GetVerifiedReaderActivityの認可済みReaderをObserveReaderActivityへ通知する。M33のスクロール証拠や実操作経路を維持。
   - tests/HagoromoChan.Tests/Program.cs：ReaderWorkActivity.Contract/Coordinator、WorkActivity.Paths/Playbackの4件だけ登録。M33の既存検査を維持。
   - CharacterReactionTests.cs：ContextualReactionKind期待種類へReaderResearch追加し、a8d85d1の共有推論IFの二候補/Reader優先/Reader予算・期限・取消関連のM108検査だけ追加。M33の新しい実スクロール・返信・未読優先回帰を維持。
   - tests/Shared/MotionPatternCoverage.cs：work-research/work-transitions、WorkActivityの追加のみ。M33の確定された混乱キーを残す。
   - tests/HagoromoChan.WindowsLayoutChecks/Program.cs：CheckWorkActivityResources登録と同メソッド全体をa8d85d1から移植。旧M33描画やM122のチェックを変更しない。固定頭頂・外髪（原寸と実WPF260）、共通足・左手・巻物遮蔽・15セル支持、安全な方向・プレビュー実コマの検査すべて維持。
4. docs/design/character-reactions.mdとdocs/features/motion-preview.mdにはM108の章と2行（用途は既存正式定義と字面完全一致）、巻物・固定頭部説明を一覧の外へ。M33の説明・名称を上書きしない。M108の残件を明記（汎用遠隔作業種類IF、Windows実機受入・main統合）。
5. mainとの差分にM33資産/context-confusion、M33文書・枝、M122/M124等の成果が新規混入していないことを確認。共有7パスではM108関係のhunkのみで、独立M33の受入結果と外部インターフェースを戻さない。exact-blobsの一致を全41パスで照合し、最新mainへ非forceで独立候補の履歴を維持。
6. 検証：固定公式SDKの新規Coreビルド＋コピーmotion-preview.md cmp、全Core回帰、新しいM33との競合・未読/直接移動/Reader期限・見送り、DesktopとWindowsLayoutChecks Windows-target Release、M108独立素材QA（head 28セル・139経路、製品106、見本53、画素と時間）、Windowsの通常起動・単発work-research/work-transitions・Test.ps1全面。旧a8d85d1の138/138は元候補の結果であり、新基礎上で改めて検証する。本人受入後に最新mainの祖先関係を確認し、別マイルストーンとして独立二親マージ・読戻し。


## 前段の検証結果

SDK10.0.405（公式SHA512照合済み）で、前段23ファイルを5d6a774の作業コピーに試験適用。別の空の作業コピーでもパッチ適用確認済み。Relay/ContractsのReleaseビルド警告0・エラー0。さらに、M33コードを一切含めず、前段のReaderWorkActivityEvidence.csと最終M108のReaderWorkActivityChecks.csを一時的なnet10.0テストハーネスへリンクし、前段Relayプロジェクトを参照した。AssemblyNameを既存RelayのInternalsVisibleToと同じHagoromoChan.Testsに設定。単一ノードReleaseビルド警告0・エラー0、Contract/Coordinatorの2件ともPASS。実行入口は既存2メソッドを直接呼び出した。通常Coreの全件やDesktopの製品統合試験の代用ではない。初回dotnet runのビルドが詳細なく失敗したため、独立ビルド・--no-build実行へ分けて正常完了。
