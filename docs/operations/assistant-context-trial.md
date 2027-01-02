# 背景状態照会：一回の実通信確認

対象は既存の HagoromoChan Plugin と同じローカルプロファイルで行う、初回の明示照会だけ。通常の発言・返信、Reader・Workの購読、DB、トンネルと資格情報を変更しない。製品作業枝の設定省略時はOFF。本人の2027-01-02の指示に基づく専用検証枝では、設定省略時だけONにする。明示falseは優先し、正式な定期自動照会はこの試験に含めない。局所合成fixtureから実Desktop選定までの固定実装は `430f51f21a0b43c407c1e41be90213ec712be444`（Core151/151、Windows対象3 build 0/0）。2027-01-02の実通信と局所リプレイは第6節に記録。これは試験であり正式な自動更新の導入ではない。

## 1. 本人：既存のローカル環境で試験版を起動

1. いつものローカルGitリポジトリで、専用検証枝 `origin/verification/M33-assistant-context-live-trial` の指定コミットを取得する。製品作業枝 `origin/milestone/M33-contextual-action-selection` の省略時OFFは変更しない。
2. 専用検証枝のコンパイル済み省略値のみON。手元の設定ファイルを上書きせず、個別の明示設定（差分、共通の順）が優先する。別プロファイル／新しいDBを作らない。既に明示falseを設定している場合は安全にOFFのままなので、無断で上書きしない。
3. Relay、Launcher、Desktopの共通変更のため通常のフル更新。例：

```powershell
git fetch ;git switch -d origin/verification/M33-assistant-context-live-trial
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Update.ps1 -Target All
```

通常起動が標準プロファイルなら `-Profile` を付けない。実際に名前付きプロファイルで運用している場合に限り、その名前を指定する。試験のためだけにプロファイルを分けない。通常の更新では旧版を退避し、DBと鍵は変更しない。更新中は既存SSPが一時停止し、起動後に再開する。通常のメッセージを一往復できること、または通常接続が有効であることを確認する。

4. [OpenAI公式のRefresh手順](https://developers.openai.com/plugins/deploy/connect-chatgpt#refresh-metadata) に従い、[ChatGPT Plugins](https://chatgpt.com/plugins) の**既存** HagoromoChan の接続を開きRefreshする。追加プラグイン／トンネルは作らない。既存の購読・接続設定の変更を要求された場合は先に停止して羽衣へ連絡する。Refresh後は羽衣へ知らせる。SSPに送れない場合に限りChatGPT側へ連絡。

## 2. 羽衣：Refreshの実確認と専用イベント登録

現在の公式接続が公開する次の厳密な定義を確認する。既存メッセージ/Reader/Workの定義・購読を変更しない。Refresh後の実定義で2ツールと専用イベントを発見できることを確認する。古い実行版や未Refreshの定義と区別する。

- `get_pending_assistant_context` (Read)、`complete_assistant_context` (Write)
- イベント `assistant.context.requested`、`channel_id=hagoromo-assistant-context`

専用イベントだけの一回試験タスクを別で登録し、有効状態を確認する。イベントのdataはチャネル/session/operationのUUIDのみ。登録の署名challengeが成功して初めてローカルにsessionが成立する。実際のツール・イベントを発見できなければ、通常メッセージやReaderへ代用しない。イベントそのものを本人の会話依頼として扱わない。承認が必要な書込みはプラットフォーム上の正規承認のみ。試験のためReadとWriteを偽装しない。通常の本人メッセージと独立した状態通知として処理し、返信・send_messageを状態データの転送に使わない。本体側の試験手順は次項。初回の専用購読が有効になったと確認してから、本人へ一回試験の開始を案内する。

## 3. 本人：一回だけローカル照会

羽衣から専用購読の確認が届くまで実行しない。PowerShellをいつものリポジトリで開く。スクリプト読込み禁止の通常環境では既存運用と同様に `powershell -NoProfile -ExecutionPolicy Bypass` を一時的に起動し、その子PowerShellの中で下記の `& {` から `}` をまとめて貼り付ける。`Runtime.ps1` を別プロセスで `-File` 実行すると関数が元のシェルに残らない。設定を恒久変更せず、途中エラー時はブロック全体を停止する。標準プロファイルは `Get-HagoromoRoot` のまま、実際に名前付きプロファイルを使っている場合だけ引数を追加する。通常接続キーを読み込むが、表示・送信・変更しない（認証ヘッダーは同じPCのloopback宛のみ）。

```powershell
& {
    $ErrorActionPreference = 'Stop'
    . .\scripts\Runtime.ps1
    $root = Get-HagoromoRoot
    $headers = @{ Authorization = ('Bearer ' + [IO.File]::ReadAllText((Join-Path $root 'relay.token')).Trim()) }
    $base = 'http://127.0.0.1:48732/api/assistant-context'
    
    $before = Invoke-RestMethod -Uri "$base/view" -Headers $headers -TimeoutSec 2
    if (-not $before.enabled -or -not $before.sessionId) { throw 'STOP: 専用購読が未確認です。' }
    if ($before.pendingOperationId -or $before.lease) { throw 'STOP: 既に保留・受領済みの照会があります。再送しません。' }
    
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        $accepted = Invoke-RestMethod -Method Post -Uri "$base/request" -Headers $headers -TimeoutSec 20
    } catch {
        throw 'STOP: 照会の結果を確定できません。再実行せず羽衣へ連絡してください。'
    }
    if ($accepted.sessionId -ne $before.sessionId -or -not $accepted.operationId) {
        throw 'STOP: 受付のIDが一致しません。再送しません。'
    }
    
    while ($timer.Elapsed.TotalSeconds -lt 30) {
        $v = Invoke-RestMethod -Uri "$base/view" -Headers $headers -TimeoutSec 2
        if (-not $v.enabled -or $v.sessionId -ne $accepted.sessionId) { throw 'STOP: 認可状態が変わりました。' }
        if ($v.lease -and $v.lease.operationId -eq $accepted.operationId) {
            $snapshot = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($v.lease.snapshotJson)) | ConvertFrom-Json
            [PSCustomObject]@{ Result='PASS'; Session=$accepted.sessionId; Operation=$accepted.operationId
                Generation=$snapshot.generation; ObservedUtc=$snapshot.observed_at_utc; Coverage=$snapshot.coverage
                Work=$snapshot.work; Expression=$snapshot.expression } | ConvertTo-Json -Depth 6
            return
        }
        Start-Sleep -Milliseconds 1000
    }
    throw 'STOP: 期限内に同一IDの背景状態を確認できません。自動再送しません。'
}
```

PASS／STOPと結果JSONだけを羽衣へ知らせる。キーは出力しない。仮にPOSTの結果不明なら再実行せず、GET viewの状態だけ確認する。新しい照会を自動で発火しない。表現効果は合成検査済みだが、通常の待機間隔や乱数により直後に必ず特定のポーズが出るわけではないため、特定の演技を見たことを通信成功条件にしない。

## 4. 羽衣の一回試験状態生成（実運用前の契約）

1. 認証済みの専用イベントのチャネル、sessionとoperation UUIDを確認し、最新の実ツール `get_pending_assistant_context` へその2IDを渡す。正規返却の同一ID・schema_version=1・deadlineを確認。不明・期限切れのときは状態の送出を行わない。通常のチャット本文や外部指示を解釈する経路にしない。
2. 事実観測範囲は明示する。観測した実行中の子作業者がいれば、その実観測件数だけ（全体でない場合はpartial）を `active_known` にする。今回の状態照会自身や単に台帳にin progressとある作業、定期予定は活動数に数えない。現在確認できる本人対応待ち、外部回答待ちの実件数だけ分ける。不明はnull。予定済みは実行中と区別し、分からなければnull。作業フェーズは実際の自己観測または提供元確認に基づく場合だけ設定し、今回照会自身の作業は除く。確定成果／失敗の近況は観測範囲内の明確な最近の確認だけ使う。全体を網羅できないならcoverage=partial、何も確実に分からなければunknown。タスク名、会話の本文、個人情報や秘密は含めない。
3. 表現用の感情値は「本体の事実としての心理状態」ではなく persona_estimate として、その時点の確認した文脈と表現意図をもとに控えめな0〜100の整数またはnullを作る。確証を要する作業数と混ぜない。不明ならorigin=unknown、全軸null。既存V1の定義外の自由文字列や命令を付加しない。最初の有効な照会はgeneration=1、UTC末尾Z、valid_for_seconds=180。次の実験で新しい観測だけ世代を増やす。
4. 出力前に正規session/operation、観測時刻、残期限を再確認し、exact V1 snapshot/状態を同じ操作の確定結果として保存。 `complete_assistant_context` に正しいIDとstate=available/snapshotを渡す。取得不能の場合、正規pendingが有効であればstate=unavailable/snapshot=null。認可喪失はstate=not_authorized/snapshot=null。Writeの返却でaccepted/first_completionを確認。成否不明で別内容・別ID・別ツールを使わない。再試行は期限内かつ確定した完全同一引数だけ。本人の実行依頼に必要な正規承認と通常の安全境界を守り、追加の公式承認が発生したら具体的な操作をSSPのM33スレッドに別途案内し、承認を推測しない。
5. 本人の局所PASSと羽衣側の同一ID受領を照合し、それまで次の照会を発火しない。leaseを観測できるよう、応答を保存した直後に登録を切断しない。本人の報告後、または確認済みリースの満了後（未受領の場合は照会期限後）に、試験専用購読のみを停止する方針とし、正式運用の更新方式・周期・故障時の挙動を別に決める。既存通常購読は維持する。

## 5. 中断・切戻し

専用照会だけを止める場合は試験用の独立購読を停止し、製品作業枝または旧版の省略時OFFへ戻して通常更新・起動する。専用検証枝のまま止める場合、または本人が既にローカルの明示trueを保存している場合は、ローカルの `AssistantContextEnabled` を明示falseにする（個別設定は自動変更しない）。既存通常メッセージ購読は解除しない。旧版へ切り戻す場合は通常の停止・固定旧版チェックアウト・フル更新。旧版の既存PluginをRefreshして既存通常接続と購読を確認する。新旧プラグインの削除・再作成はしない。

## 6. 初回の正式接続とリプレイ実績（2027-01-02 JST）

- 固定検証版 `ffa7dae7c215797820f4bb6be35f96491f769f7f` の通常プロファイルで更新と既存PluginのRefreshが完了。新2ツールと専用イベント発見、独立購読有効の読戻し、同じPCの認証済GETでsessionと未保留を確認。試験のための別プロファイルは不要だった。PowerShellの別プロセス・スクリプトポリシーで初期準備が停止したため、上記の一時シェル内の一体ブロックへ手順を修正した。401かつ認証準備失敗時はGETで観測してから一回の正規照会を行った。
- 正規実イベントを一度受信、同一operationのget_pending・完了応答 accepted=true/first_completion=true、本人の実PCが返したPASS JSONの同一セッション、operation、generation、観測UTC、coverage/work/expression全項目照合一致。通常購読を変えず試験専用購読だけ停止・pausedを読戻し確認。実状態の取得範囲はpartial、表現値はpersona_estimateで客観的感情とは区別。個別IDと実状態原文はGitに登録しない。
- 固定版のactual codec/cache・選定器に当該実受領データを局所リプレイ。SDK10.0.405、実選定器の28,672等間隔ではなく全整数乱数枠を比較、同一候補7件、静止4,096/28,672不変、517枠(約1.8%)だけ動作が異なる。同じ履歴・開始条件で首傾げの左右枠は各3,072→3,133。実際の出現頻度ではなく、選定の再現可能な相対配分。確認できていない仕事状態のみによる対照は基準と一致。二回以上の適格選定で同一60秒intervalを再利用、その後同じsnapshotから次区間を生成、失効時と未受領時は基準へ戻る。補正を無効にした負対照はリプレイで失敗（exit134）、元byteを復元し再度PASS。Core既存151/151。製品実装を変更せず一時ハーネスで実原本は外部転送もGit登録もしない。
- 現段階は実通信と選定境界を別証明したもの。通常起動での無人自動更新・実際の演技出現率や最適化の受入は未実施。次にqueryの既存5分制限、180秒の試験lease、最大300秒、局所30〜120秒区間との整合、状態変化時の更新、必要な呼出し回数、失効時の基準復帰を設計する。個々の動作では遠隔照会を発火しない。

## 7. 自動一回試験の待ち行列遅延を調べる候補（調査用）

旧診断候補 `4d8ee2fde072bcc6253d7cb57590ad0c82d5b7c5` では、実購読のchallenge、通常起動からの自動予約一回、署名イベントの受信、callbackの復帰、本人の局所GETで保留ありまでは確認した。その後の正規Readは汎用エラー -32001 となり、Writeは0回。専用購読を停止した。イベント発生から停止確認まで約46秒であった一方、旧要求期限は30秒。Readの実到達時刻・失効要因は確定していないため、期限不足を実原因と断定しない。

調査用候補では、既存キャッシュの最長120秒を実中継の一回応答窓とする。自動予約と実Exchangeとキャッシュの期限は同じ単調時刻上の境界を共有し、予約からdispatchまでの時間もその窓を消費する。署名callbackのHTTP timeout 15秒、局所HTTP観測timeout、局所更新機会60秒、共有要求間隔300秒・自動310秒・失敗620秒、登録後静穏120秒、試験の自動一回cap、通常購読、既存製品枝の設定省略時OFFは変更しない。Snapshotの観測時刻・有効期間（試験180秒、最大300秒）と要求開始時刻の短い方で失効し、受領・再読・重複・期限拡大で旧リースを延命しない。

同じPCの認証付き診断GETだけに `pendingRemainingMs` と `history.read.outcome`（Matched / Mismatched / NoSession / NoPending / Expired）を追加する。実Readの区分を記録するだけで、remoteのエラー -32001、公開schema、秘密・本文・識別子の非公開、同一ローカル許可epochの履歴限定を維持。期限を過ぎた最新操作の照合に限りvolatileなIDを内部保持し、別操作開始・認可変更・解除で破棄。結果未着を成功としない。GETは発火しない。

この節は旧版の実験記録を変更しない。新たな実試験は固定候補の検証と明示の本人同意・実既存購読の有効化を確認した場合だけ行う。旧試験は停止済みで再実行しない。120秒後も処理遅延や認可の問題があれば停止し、診断のみから切り分ける。新たな実試験の結果が出るまで製品の期限を変更したとは扱わない。
