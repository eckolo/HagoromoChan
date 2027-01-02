# 背景状態照会：一回の実通信確認

対象は既存の HagoromoChan Plugin と同じローカルプロファイルで行う、初回の明示照会だけ。通常の発言・返信、Reader・Workの購読、DB、トンネルと資格情報を変更しない。製品作業枝の設定省略時はOFF。本人の2027-01-02の指示に基づく専用検証枝では、設定省略時だけONにする。明示falseは優先し、正式な定期自動照会はこの試験に含めない。局所合成fixtureから実Desktop選定までの固定実装は `430f51f21a0b43c407c1e41be90213ec712be444`（Core151/151、Windows対象3 build 0/0）。実際のWindowsとクラウド購読の動作は未確認。

## 1. 本人：既存のローカル環境で試験版を起動

1. いつものローカルGitリポジトリで、専用検証枝 `origin/verification/M33-assistant-context-live-trial` の指定コミットを取得する。製品作業枝 `origin/milestone/M33-contextual-action-selection` の省略時OFFは変更しない。
2. 専用検証枝のコンパイル済み省略値のみON。手元の設定ファイルを上書きせず、個別の明示設定（差分、共通の順）が優先する。別プロファイル／新しいDBを作らない。既に明示falseを設定している場合は安全にOFFのままなので、無断で上書きしない。
3. Relay、Launcher、Desktopの共通変更のため通常のフル更新。例：

```powershell
git fetch ;git switch -d origin/verification/M33-assistant-context-live-trial
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Update.ps1 -Target All -Profile thread-preview
```

実際の起動プロファイルが `thread-preview` でない場合だけ、同じ実プロファイルへ置換（標準なら `-Profile thread-preview` を省略）。通常の更新では旧版を退避し、DBと鍵は変更しない。更新中は既存SSPが一時停止し、起動後に再開する。通常のメッセージを一往復できること、または通常接続が有効であることを確認する。

4. [OpenAI公式のRefresh手順](https://developers.openai.com/plugins/deploy/connect-chatgpt#refresh-metadata) に従い、[ChatGPT Plugins](https://chatgpt.com/plugins) の**既存** HagoromoChan の接続を開きRefreshする。追加プラグイン／トンネルは作らない。既存の購読・接続設定の変更を要求された場合は先に停止して羽衣へ連絡する。Refresh後は羽衣へ知らせる。SSPに送れない場合に限りChatGPT側へ連絡。

## 2. 羽衣：Refreshの実確認と専用イベント登録

現在の公式接続が公開する次の厳密な定義を確認する。既存メッセージ/Reader/Workの定義・購読を変更しない。現時点（実起動前）では既存プラグインにこの2ツールとイベントはない。Refreshが成功して初めて、その最新の実定義に従う。

- `get_pending_assistant_context` (Read)、`complete_assistant_context` (Write)
- イベント `assistant.context.requested`、`channel_id=hagoromo-assistant-context`

専用イベントだけの一回試験タスクを別で登録し、有効状態を確認する。イベントのdataはチャネル/session/operationのUUIDのみ。登録の署名challengeが成功して初めてローカルにsessionが成立する。実際のツール・イベントを発見できなければ、通常メッセージやReaderへ代用しない。イベントそのものを本人の会話依頼として扱わない。承認が必要な書込みはプラットフォーム上の正規承認のみ。試験のためReadとWriteを偽装しない。通常の本人メッセージと独立した状態通知として処理し、返信・send_messageを状態データの転送に使わない。本体側の試験手順は次項。初回の専用購読が有効になったと確認してから、本人へ一回試験の開始を案内する。

## 3. 本人：一回だけローカル照会

羽衣から専用購読の確認が届くまで実行しない。PowerShellをいつものリポジトリで開き、実際のプロファイル名だけを合わせて実行する。通常接続キーを読み込むが、表示・送信・変更しない（認証ヘッダーは同じPCのloopback宛のみ）。

```powershell
. .\scripts\Runtime.ps1
$root = Get-HagoromoRoot 'thread-preview'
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
