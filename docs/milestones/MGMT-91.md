# MGMT-91 自動テストの例外ログ共通化

> 本文は当時の実装・受入記録。2027-01-02の本人指示により、閉じたテスト実行では例外メッセージ／内部例外のサマリとDebugのスタック・stderr詳細を出す方式へ変更する。後続の [MGMT-135](MGMT-135.md) のマージ成立後はそちらを現行契約とする。重大度・合否・独立継続等は継承し、過去の実績は書き換えない。

- 目的: 個別テストでの手書き出力に頼らず、自動テストの例外・異常終了に適切な重大度を付ける。
- 対象: 共通ランナーと登録済みの Core・WindowsRuntime・WindowsLayout。新規テストも同じ出力方式を使えるようにする。M45・MGMT-69の入口とレベル順を継承する。
- 対象外: SSP本体の動作中ログ、M83の履歴表示・受入、検査項目の改変。
- 作業枝: `milestone/MGMT-91-shared-test-exception-logging`（分岐元 `40ccc038279343765bc7a9857176a09b42b5df56`）。担当: AI。
- 根拠: 2026-12-13 JST 利用者指示。描画テストに閉じないため独立登録。

## 完了条件

- 捕捉箇所で回復後の続行可否と失敗範囲を判断する。回復した異常はWarning、実行・検査失敗はError、続行不能はCriticalを基本とし、例外型だけで一律に決めない。原因を復元できない外部終了は推測せず、終了値と工程を保存する。
- 重大度付きの診断と、最終合否・失敗ID・終了コードを分ける。最低レベルを変えても結果は同じ。標準エラーや異常終了を黙殺せず、例外表示の重複・機密や会話本文の出力を避ける。
- 共通出力と既存の全入口で、回復・検査失敗・続行不能・ログ抑制の対照を検証する。Windows実行と模擬プロセスの結果を区別する。

## 進捗

- 2026-12-27: 設計・実装候補。対象枝の分岐元の TestSuites.json では Core と WindowsRuntime が同じ Core テスト exe を使い（WindowsRuntime.ControlPipe は名前指定）、WindowsLayout は専用 WPF exe。対象外の M05 preview 手動入口と製品 src は変更しない。
- 棚卸し: Core は個々の検査例外を生の標準エラーへ出し後続実行し、登録異常は未捕捉だった。Layout はアサーションと続行不能を個別判定し、生例外文字列を出力していた。ランナーは一覧・ビルド・実行の捕捉と、任意の Git 版取得・一時成果物削除、外部プロセス終了を別々に扱っていた。期待例外の検査は異常回復ではないため従来どおり診断しない。
- 共通契約: テスト側の捕捉箇所が Warning/Error/Critical を選択。Core/WindowsRuntime の個別失敗は Error、登録異常は Critical。Layout のアサーションは Error、実行不能は Critical。例外型・HRESULT・メソッド名と行番号（ファイルパスなし）を出し、生の Message/Data/ToString/内部例外本文は出さない。Layout の明示的な合成 fixture アサーションだけ診断理由を保持し、結果行に重複させない。
- 共通 Test.ps1 は今までの最低レベル順、一覧・名前指定、ビルドの分離、失敗後の独立実行、合否・失敗ID・外部終了値を維持。子プロセスの stderr は並行で排出し、本文ではなく文字数、工程、終了値で診断。正常終了で stderr があれば Warning、既知の検査失敗・ビルド失敗は Error、結果のない異常終了・起動不能は Critical。stderr を原因と断定しない。補助的な版情報取得・後片付けの異常は Warning。
- 検証: Core.TestDiagnostics を新設し、同一の合成例外を3重大度で記録し、秘密値・本文・Data が出ないことを対照する。共有入口では全レベル・成功/失敗・結果行/ID/終了値・外部 stderr・原因不明終了・ビルド失敗・一覧/選択を模擬実行し、実 SDK の Core 回帰・Windows ターゲットビルドと区別する。実 Windows の結果は別記録とする。
- 状態: 検証中。Dot cloud の今回の子作業環境は読取専用のため、本候補の実行検証は未実施。次の担当 AI（親作業者）が正規 checkout で共有入口の回帰とビルドを実施し、計測結果を追記する。利用者のアクションは現段階ではなし。

## 確認候補の回帰（2026-12-27 JST）

- 確認対象コード `53590ecddf3631a2376af20b6db2e85c144f1393`（8ファイルの候補、最新main `40ccc038279343765bc7a9857176a09b42b5df56` から分岐）。羽衣ちゃんのコンピュータに正規checkout、.NET SDK 10.0.401、Release Core122/122成功、Windows対象Desktop／WindowsLayoutChecksビルド警告・エラー0。Core.TestDiagnosticsで合成例外の3重大度、秘密値／本文非出力を確認。WindowsRuntimeとWindowsLayoutのWindows上の実行は未実施。
- PowerShell 7.4.22 Linux実入口：`-TestName Core.TestDiagnostics -LogLevel Information` と `None` は1/1、一覧には全3入口（Windows専用ID含む）、存在しないCore名は子exit2・最終exit1。全体実行はCore122/122、WindowsRuntime/WindowsLayoutは明示SKIP、PARTIAL・exit0。通常の既定並列ビルドが旧main・本候補双方で0エラー／exit1になる環境要因を再現したため、検証環境内のみ実dotnetのbuild引数に `-m:1 -p:UseSharedCompilation=false` を加えるラッパーを用いた。製品の共通スクリプトやSDKの契約を変更せず、この結果はWindowsの既定ビルド成功を意味しない。
- 共通Test.ps1を合成ネイティブ子プロセスで実行（Windows識別値は模擬、実Windowsと区別）。7つのLogLevelで各RUN/PASS/FAIL/失敗ID・exit1が一致。正常Core＋stderrはWarning、既知WindowsRuntime検査失敗はError、結果なしWindowsLayout異常exit17はCritical。Noneで重大度行0、合成秘密stderr本文0、全レベルで後続検査実行。Core／WindowsRuntimeビルドexit19でもrun SKIP・後続Layoutを実行、Trace/Noneで合否とIDを維持。原因不明のものは工程・終了値・stderr文字数のみ記録した。
- 確認候補への追加差分は本記録のみ。製品・テスト実装は確認済みコードから変更なし。次の担当は利用者：Windows上の通常のテスト入口 `powershell.exe -NoProfile -File .\\scripts\\Test.ps1 -LogLevel Information`（候補のリポジトリルート）で全登録検査を実際に実行し、末尾のsummary／失敗ID・重大度（失敗した場合）を返す。既存の製品ビルド・通常SSP・認可・購読は変更不要。Windows PowerShell 5.1でのProcessStartInfo経路とWindowsRuntime/Layoutの実行を確認するまで完了統合しない。

### Windows 実行で判明した既存検査の不整合と出力修正候補

- 実機候補 `116f10580b8e10054220431c44178f7c58d5d2f5`: 全3ビルド成功、Core 121/122（LegacyPromotedRevision の一時DB削除で IOException HRESULT=0x80070020）、WindowsRuntime 1/1成功、WindowsLayout は `all local-action sheets are mapped` で失敗。いずれもログ修正が失敗を隠していない。日本語のSDKビルド出力にUTF-8をCP932として読んだ形の文字化けがあった。
- main `40ccc038279343765bc7a9857176a09b42b5df56` と照合: CloudTitleEvidenceChecks.cs は同一 blob `2382a5172e46b84daffdc86fbeae0319a587bd86`（直接SqliteConnectionのみPooling指定なし、ChatStoreはPooling=false）。テスト専用接続のみPooling=falseに統一し、後片付けもアサーションも変更しない。Windowsでのファイル共有違反解消は再実測待ち。
- 描画検査の集合判定はmainと同文。mainのLocalMotionCells.Keysは既に6個＋M33のidle-glance-left/right/idle-breezeの9個を登録している（CharacterReactionState.cs `49e0eba23054e703af22a8076ea599c1bf7a9e92`）。前段で9キーの素材/crop/足元等を検査してから古い6件の固定集合に失敗する。期待集合に既存の3件を加えて厳密一致を維持、描画・資産・製品変更なし。後続の描画回帰も再実行する。
- .NET SDKのUTF-8 CLI出力契約に合わせ、dotnet子プロセスのみに標準出力・標準エラーのUTF-8読み取りおよびDOTNET_CLI_FORCE_UTF8_ENCODING=1を設定。登録テストexeはリダイレクトされた出力先のみUTF-8 StreamWriterを使用し、端末のコードページを変更しない。Core.TestDiagnosticsで合成日本語診断を出力し、実入口のInformationで表示・Noneで抑制を確認する。
- 追加実機確認（未実施）: 同修正候補で `powershell -NoProfile -ExecutionPolicy Bypass -File .\\scripts\\Test.ps1 -LogLevel Information` を再実行。ビルド日本語の可読性、Core合計122、WindowsRuntime 1件、WindowsLayout全件の結果を確認。失敗時も未確認の項目を合格扱いしない。既存の通常SSPを停止する必要なし。

### Windows 2回目結果と検査網の補強（候補）

- 実機候補 `9ea535041f4cd23fc02352175488cc9ddd925495`: Core 122/122、WindowsRuntime 1/1、3プロジェクトのビルド成功、日本語出力正常。WindowsLayout は前回の不整合箇所を越え、CheckConversationRestFrames で MissingMethodException（HRESULT=0x80131513）。未実行の後続判定を成功扱いしない。
- 原因: mainから存在する旧Activator.CreateInstance(stateType, [false]) はCharacterReactionState(bool, Func<int,int,int>?, Func<string,bool>?) に対し引数が1個。C#の既定引数は反射で補われない。モーション素材・状態・サンプル・フレームは既存InternalsVisibleToを使って型付き入口へ変更し、挙動条件・時間・ピクセル比較を維持。DesktopPanels、HistoryBodyMeasurement、NativeHistoryStack、NativeDesktopも型付き生成・呼出しへ移し、残るprivate WPF反射は旧mainの4 partial と名前・引数個数を照合。反射でメソッド名・引数個数が合わない場合は操作名を示して失敗する。製品コードの公開範囲は変更しない。
- プール前提の追加照合: ChatStoreのSqliteConnectionStringBuilderはDataSource=databasePath、Mode=ReadWriteCreate、Pooling=false（main blob `4658cf14603314e819cdf9836f41a465272d4f82`）。直接接続を使うProgram.csのlegacySchema、CloudConversationChecks.csの旧読取もPooling=False。前回のLegacyPromotedRevision修正は同じ本稼働接続条件に統一したもので、製品動作を変えていない。この候補で追加変更なし。
- 利用者の指示に従い、製品定義から期待値を生成しない共有検査 MotionPatternCoverage を導入。独立したローカル描画9種・セル3枚/寸法/足位置、プレビュー28種、状態enum19種の完全一致（重複も拒否）を既存Core.MotionPreview.DefinitionsとWindowsLayoutで検査する。追加・削除・置換・重複の陰性対照も実行予定。WPFの実埋込リソース名を独立期待集合と照合し未登録PNGも検出、描画の全キー・全セル走査を維持する。プレビュー文書の重複行も除去せず検出する。共通runner manifestの3入口、Core登録の重複ID検査・MotionsのPreviewAlias/重複キー検証は現行維持。既存検査が手作業で定義する全製品分岐を機械的に推定する仕組みは今回未導入。以降の変動する製品パターン群でも独立期待集合・全件走査・欠落/追加/重複の陰性対照を採用する方針とし、対象ごとの期待値を明確化する（全製品再設計は本MGMT-91の範囲外）。
- 次の検証: Coreの定義検査と全件、Windows対象ビルド、WPF埋込リソース一覧採取、同一版を実Windowsで共通入口から実行して、反射修正後の後続判定まで確認。静的照合とWindows実測は別記録。利用者の通常稼働SSP停止は不要。

- 補強追補: 状態enum・プレビュー一覧の照合だけではプレビュー別名の定義（Shutdown等）が削除されてもプレビュー件数が不変となり得る。既存製品に全MotionDefinitionを列挙する公開入口がないため、テストのみにprivate static Motionsの構造検査を追加。フィールド名・IReadOnlyDictionaryのキー型・実際の辞書型・キー19件独立完全一致を検査し、欠落／追加／型変更を明示失敗にする。メソッドのreflection invokeや製品変更はしない。Core.MotionPreview.DefinitionsとWindowsLayoutの双方を対象とする。

### Windows 3回目の瞬き検査と独立検査継続の候補

- 実Windows `1466d81235195d4d96642a0f2256fcffaca13a49`: build成功0警告/0エラー、local-action厳密素材/crop/anchor合格、後続CheckStandardIdleBlinkで `Blink moved pixels above or below the eye region`。反射修正は実測成功。Core122/122、Windowsターゲットbuild、PE埋込素材9/9、alias定義脱落の陰性対照はAI環境で確認済み。残るWindows判定の結果は未取得。
- mainの同一検査・M33仕様との照合: 原素材実寸Mascot530×780、Reactions864×1104の288×368セル、Unread288×368。foot-bottom anchorから両DPIの描画位置で眼領域は旧0.37〜0.57帯に収まるため、帯上端が直接原因とは断定できない。親担当のPIL/numpy Pbgra32相当計算では通常/新着両方の半閉じ3214画素・完全閉じ3359画素の差分bbox=99,125〜199,164（右下exclusive）、独立2眼矩形外0。元閉じ素材をそのまま使うと領域外56681/56249画素差分。状態コードのLinux実行でも1020ms通常Idle/frozenまたはUnread/unread、6020/6060ms eye-blinkまたはunread-blinkのcell0/1と正しい。WPFの実画像形式・合成差の原因は未確定。
- テスト修正: 仕様の目元外固定を緩和しない。独立ネイティブ2眼矩形のPbgra32ソース画素完全比較、実画面への同じWPF描画経路の独立マスク（面積の上限も検査）、実際の描画位置の一致、基準画像だけPbgra32化する原因切分け対照を追加。実renderの眼領域外に1画素でも差があれば失敗を維持し、通常/新着、両DPI、半/完全閉じ、状態/コマ、pixel format、変更個数・bbox・最大チャンネル差を診断に出す。判定基準の弱化・製品画像/描画修正はしない。M33側の真の製品不具合なら別途追跡する。
- 既存WindowsLayout検査IDは維持。独立した7件の事前検査と1件の一連の会話レイアウトを8群として実行し、他群へ安全に進める失敗はError＋群名、群別結果を記録、全体非ゼロ。WPF dispatcher停止・Window境界不一致・致命的資源例外は継続不能Criticalで中断する。相互依存のある会話レイアウト内部は途中から継続しない。通常起動中のSSPには触れない。次の実機確認は候補のWindowsLayout 1件を通常共通入口から再実行し、全8群の結果と上記診断を採取する。

### Windows 4回目の診断結果と比較契約の精密化

- 実Windows `84d6ff8ceb58094b59bfa0b5d2c18578a30f1c99`: 独立群のうち5件成功。瞬きの通常/新着・DPI1の半/完全閉じではnative眼外0、実render Bgra32→Pbgra32 の眼外差分通常15684/新着15834画素・最大1、normalized baseline眼外0、baseline-format-control眼外同数・最大1。DPI1.25は失敗記録なし（同候補コードは失敗時に記録するため当該4相の通過を推認、個別PASSログではない）。裸の異なるピクセル形式を比較した丸め差であり、同形式の眼外固定は成立。
- 追補候補ではnative・同一Pbgra32基準からの実renderを眼外差分0で検査し、旧Bgra32→Pbgra32実render差分ベクトルが基準の形式変換対照だけで眼外の全画素・チャンネルについて完全一致することも検査（unexplainedOutside=0）。基準変換前後のnative値も一致させる。最大差1などの許容値は導入しない。各相の情報ログを追加。
- 風の独立姿勢検査失敗について、mainと候補の同一素材blob `7ce85c583eb7e6d69c0a5dee2a333392482ea3a5` を親担当がPbgra32相当で解析。左右視線6セル・風3セルの下半身y220..367差分0。風cell0の頭頂範囲y0..114差分0、cell1は723画素（x99..194/y101..114、最大196）、cell2は128画素（x108..132/y108..114、最大122）。既存M33の「頭頂固定」と素材・検査の範囲整合を別途M33所管で判断する。現検査の115行基準を狭めず、全セル・全対象領域の差分を報告するよう診断だけ補強。素材・描画は変更しない。
- 会話LayoutのMarkdown復帰判定はM95受入候補 `be12817f888690642b7dd4ff10854e5f489f876f` およびmainと同文。M95ではリンク有効化、Windows自動描画実行未確認。現行NavigateHistoryは選択/展開先を更新してArrangeし、HistoryPresentationのprotected/manual/open状態で折畳みを決定、表示を離れた場合だけopenを解除する。合成の高さ制約と保護計算の差、前カードが保護対象か、実際の選択/本文状態は静的に断定不能。判定を変えず、合成ID/anchor/pin/displayed/ポリシーcollapse/本文型・長さ・prefix一致/保護先/予算を追加診断（本文自体は出さない）。後続の連続した会話検査は依存するため未実施として残る。
- MGMT-91の共有診断契約と独立群継続の実機動作は、既存失敗の捕捉・後続別群の実測を通じて確認済み。上記のM33/M95等の製品または検査前提に属する未解決項目を本MGMT-91の製品変更で修正しない。追補候補のWindows実測は未実施。関連マイルストーンで責務を分けて追跡する。

### 追補候補の検証と統合判断待ち（2026-12-27 JST）

- 追補コード `45eb5aad26a13e19df519c0fa741d8147e5514f5`（tree `3acc0642ab4dac3d53d94e3ce252d5e609416bfc`）を羽衣ちゃんのコンピュータで正規 checkout し、SDK 10.0.401 で Windows ターゲット Release ビルドを実施、警告・エラー0。変更は WindowsLayout の比較と診断、および個別記録のみ。最新実 Windows の再実行は未実施。直前の 84d6ff8 の実 Windows でログ・独立群の継続・失敗検出を確認済み。Core 122/122、WindowsRuntime 1/1、日本語出力は既報の確認対象で成功。実機結果を候補の全件合格と扱わない。
- 利用者の明示方針を AGENTS.md の作業と検証へ反映。動作の追加・欠落を独立期待値と全件照合で自動検知する。MGMT-91の変更には製品コード・素材を含めない。既存の風・Markdown失敗を合格扱いや検査無効化せず、別所管で追跡する案を提示する。既定の全件成功を満たしていないため、統合・完了判断は保留。

### 利用者の受入と残件分離（2026-12-27 JST）

- 利用者は共有ログを統合して既存2件と最新実機確認を別所管へ追跡し、M105へ進む進め方を了承した。追加統合を先に実施する指示に従い、[MGMT-112](MGMT-112.md) の2親登録マージ `607523dfb151071c54de4ff155a9c4fedf65aa99` をmainに反映・読戻し確認済み。風の頭頂固定範囲・素材は [M33](M33.md)、古いMarkdown折畳み復帰は [M110](M110.md)、最終実機回帰は [MGMT-111](MGMT-111.md)。既存2失敗は合格扱いせず、製品コード・素材・検査の無効化はなし。
- 受入確認コード `45eb5aad26a13e19df519c0fa741d8147e5514f5` とテスト方針文書候補 `dbb1e6f68472ff3b01c1ef730e0de700715fb56b`。実 Windows は直前 `84d6ff8ceb58094b59bfa0b5d2c18578a30f1c99` で診断契約と独立群続行、Error/Critical・失敗ID・終了値を実測。Core122/122、WindowsRuntime1/1、日本語正常を前候補で確認。最新追補Windows対象ビルド成功、実Windows未実施。追加差分は登録7文書と完了記録であり、コード・素材は確認済み候補と同一。合意した分界によりこのマイルストーンを完了候補とし、全検査合格の判断は保留する。
- 統合予定（2親マージとmain読戻し成立時にのみ有効）。以降の追加実機確認はMGMT-111で管理する。
