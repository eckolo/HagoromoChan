# M33 自動背景更新：一回限定の実機確認

対象は既存標準プロファイル（実際に利用している名前付きプロファイルならその名前）と既存HagoromoChan Plugin。製品作業枝 `origin/milestone/M33-contextual-action-selection` の既定OFFは維持する。専用検証枝 `origin/verification/M33-assistant-context-automatic-trial` だけ、省略値で背景参照/自動更新をONにし、一つのRelayプロセスで最大1回の自動予約を消費前にラッチする。失敗、不明、別sessionでもそのプロセスでは再予約しない。手動照会は試験中行わない。既存通常設定・DB・資格情報は書き換えない。明示falseは優先。再起動時に上限が新しくなるため、実通信確認中は再起動しない。旧最初の実通信試験購読は停止済みで、新しい実試験の明示同意と確認前に再開しない。

## 久乃さん：固定検証版を起動する準備

1. 羽衣から案内された固定SHAを `origin/verification/M33-assistant-context-automatic-trial` で取得し、次のPowerShellコマンドで既定の一括テストを行う。`git rev-parse HEAD` が案内SHAと一致することを確認し、テストがPASS Allなら通常のフル更新を行う。失敗した場合は更新せず終了結果を連絡する。

```powershell
git fetch ;git switch -d origin/verification/M33-assistant-context-automatic-trial
git rev-parse HEAD
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test.ps1 -LogLevel Information
# PASS All と固定SHAを確認してから
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Update.ps1 -Target All
```

標準プロファイルは追加引数なし。通常運用が名前付きの場合だけ同一 `-Profile`。別のDBや設定を作らない。更新後に通常接続が有効・羽衣ちゃんが表示中かつアニメーション有効であることを確認。試験の準備完了と実通信の一回試験を行ってよい旨を連絡する。製品と同じ定義のためプラグインRefreshは必要な定義が実際に欠ける場合だけ。手動の `POST /request` は行わない。

## 羽衣：自動一回試験の起動・終了

- 現在の公式ツール定義の `get_pending_assistant_context`、`complete_assistant_context`、`assistant.context.requested` / `hagoromo-assistant-context` が正規に発見でき、本人の実機準備と自動一回試験への明示同意が成立して初めて、専用試験の既存タスクを確認・必要な更新をして有効化する。重複登録しない。通常メッセージ/Reader/Work購読は変更しない。
- Relayの最短起動待ち310秒、局所粗い観測60秒。新しい検証済みsessionが成立し、通常表示かつ有効背景がないとき、Desktopから実際の自動照会を一度だけ発火する。手動の起床や別イベントで代用しない。開始から最長12分の観測を予定し、確認不能なら停止・未確認と報告。実通信は1回を上限とし、同一operationを厳密相関して期限内の正規V1結果を確定する。実験用のcapは前述の一プロセス内の一回制限であり、購読を試験後も放置し続ける理由にはしない。羽衣側も同一試験の別operationを処理しない。旧明示照会後の状態とは区別し、実自動eventと実応答の観測時刻を記録。
- 実応答がaccepted/first_completionなら、本人に局所GETで同一IDを確認するよう短く連絡する。結果の有効期間内に読み戻せるよう、結果の即時確認／定めた期限までは購読を早く切断しない。成功報告または期限後、専用購読だけを停止し読戻し確認。本人が結果を見られなかった場合にも新しい自動照会を発火しない。通常メッセージ/Reader/Work購読・既存DB・設定を維持する。

## 久乃さん：結果をGETだけで確認

羽衣からの実応答受領連絡後に、PowerShellをいつものリポジトリで一時起動し、次のブロックを貼り付ける。手動POSTを含まない。通常キーは同一PCの認証ヘッダーにだけ使用し、表示・送信しない。出力されたPASS/STOPとJSONを連絡する。実運用の選定は固定候補内であり、必ず特定ポーズが出ることは通信の成功条件ではない。

```powershell
& {
    $ErrorActionPreference = 'Stop'
    . .\scripts\Runtime.ps1
    $root = Get-HagoromoRoot
    $headers = @{ Authorization = ('Bearer ' + [IO.File]::ReadAllText((Join-Path $root 'relay.token')).Trim()) }
    $v = Invoke-RestMethod -Uri 'http://127.0.0.1:48732/api/assistant-context/view' -Headers $headers -TimeoutSec 2
    if (-not $v.enabled -or -not $v.sessionId -or -not $v.lease) { throw 'STOP: 有効な背景受領を確認できません。手動照会しません。' }
    $snapshot = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($v.lease.snapshotJson)) | ConvertFrom-Json
    [PSCustomObject]@{ Result='PASS'; Session=$v.sessionId; Operation=$v.lease.operationId; Generation=$snapshot.generation; ObservedUtc=$snapshot.observed_at_utc; Coverage=$snapshot.coverage; Work=$snapshot.work; Expression=$snapshot.expression } | ConvertTo-Json -Depth 6
}
```

# 試験終了

試験枝のON初期値と一回capは製品に統合しない。実通信試験の成否、実機回帰、保持と表現の評価を別々に確認し、製品枝の実際の定期採用を本人と決定する。失敗しても通常通信を停止せず、追加の自動起床・新しい購読・負荷を自動増加させない。

## 固定候補の事前検査

製品固定版 4feaa59350d7e0b41e67c0c73fd35f33c51c9c00 のみを親に使用。SDK10.0.405、Core157/157、Windows対象3 Release各0/0。試験cap消費を取り除く負対照は0/1 exit1、元byte復元後Core157/157。実Program一時プロファイルの省略ON・明示OFF・手動のみ各health200、view200/404/200、購読なしauto POST403/404/403。実遠隔起床は0。最初のcap負対照はコンパイル時点で拒否されたため、消費値falseの負対照で実検査の失敗を検出し直した。Windows実機と実自動起床は未実施。

## 自動通信未受信後の独立診断候補（2027-01-02 JST）

初回自動試験はWindows Test.ps1 All PASS、固定試験枝全更新・通常起動・一回同意後、12分の観測で専用イベント受信0、complete 0。専用購読を停止・読戻しした。停止後の局所GETは enabled=true、sessionId=null、pendingOperationId=null、leaseなし。固定コードの解除処理は登録とsession/pending/leaseを消去するため、**試験中のsession有無はこの観測から判断しない**。GET出力時のPowerShell strict modeによるnull lease参照エラーも通信失敗ではない。原因未確定。既存試験は再起動・再発火せず終了した。

この診断候補は固定試験枝 cce40ea0fec0c0c4aed528b2502635982afaf033 を基点とする独立の仮改修であり、製品枝・main・素材・状態選定方式・既存の通常購読は変更しない。ローカル権限・通常のMCP接続・exact session・排他・300秒共有レート・310秒起動待ち・失敗backoff・一回capは維持。診断試験だけ、正規登録成立から追加120秒のquietを設ける。登録が起動310秒直前/以後でも局所GETで成立を確認する時間を設け、quietでcapを消費しない。手動照会の境界は変更しない。GET自体は予約・更新・外部送信をしない。

### read-only 診断と分類

認証付き同一PCの `GET /api/assistant-context/diagnostics` は診断試験のみ提供（通常構成では404、通常Bearer以外は401、Originは403）。同じローカルgrant内のbounded in-memory分類だけを取得する。私的なURL・credential・session/operation ID・原文・タスク/表現データを含めない。別grant・失効で履歴を消去する。購読解除でも同じgrantでは実履歴を保持し、解除後も確認できる。

- enabled / automaticEnabled：局所機能とautoの現認可。sessionPresent / pendingPresent / leasePresent：その時点の正規メールボックスの有無。trialCapConsumed：実際の試験プロセスの単発予約消費。sessionAgeMs：同一登録の実monotonic経過。sessionQuietMs：試験だけの追加待ち。
- history.subscriptionAttempts、lastVerifiedUtc、subscription（Attempted / Verified / VerificationFailed / Invalid / GrantRejected / UnsubscribeUnmatched）、removal（Replaced / Unsubscribed / GrantChanged / Expired / InvalidClock / CallbackAuthorizationLost / NotAuthorized / Disabled）を分ける。クラウドの有効表示はRelayでのチャレンジ成功の代用にしない。
- history.automaticAttempts と automatic：実際に局所auto POST入口へ来た要求の判定。SessionQuiet / TrialConsumed / NotOptedIn / PresentationInactive / NoSession / WrongSession / Pending / Throttled / Reserved / NotDispatched / WakeReturned などを区別。要求が来ていない場合に表示活性やDesktop内部の判断を推測しない。
- dispatch：Started / CallbackReturned / CallbackFailed / Cancelled / UnknownFailure。局所HTTPの202やWakeReturnedはcallback成功やDot処理成功ではない。確認されたHTTPエラー番号だけを保持（成功はexact番号を捏造しない）。originはautomatic/manual。completionは正規受領/明示unavailable/認可失効/期限切れなど別の事実である。
- 観測時刻は診断カテゴリの記録時刻でありremote発行時刻を推測しない。診断は永続化しない。Relay再起動で履歴・登録・capが変わるので以後も再起動の自動再試験は禁止。

### 次の一回限定試験（新たな本人同意時のみ）

1. 固定診断候補を通常プロファイルで起動し、本人が通常接続・表示・アニメーション有効、一時PowerShell準備、**新たな一回の試験への同意**を連絡する。製品版の設定変更はしない。明示false優先。
2. 羽衣は専用タスクだけを有効化し、局所診断を直ちに確認する。以下のコマンドはプロファイル名を必要な場合だけ合わせる。正規sessionPresent=true・history.subscription.Outcome=Verified・enabled/automaticEnabled=true・cap未消費を実観測する前に「通信試験開始済み」と扱わない。60秒以内に正規登録成立を確認できなければ、原則そこで専用タスクを停止し、観測した分類をもとに次を判断する。追加のquiet120秒はautoが予約する前の診断時間であって正規購読成立を推測する理由ではない。

```powershell
& {
    $ErrorActionPreference = 'Stop'
    . .\scripts\Runtime.ps1
    $root = Get-HagoromoRoot
    $headers = @{ Authorization = ('Bearer ' + [IO.File]::ReadAllText((Join-Path $root 'relay.token')).Trim()) }
    Invoke-RestMethod -Uri 'http://127.0.0.1:48732/api/assistant-context/diagnostics' -Headers $headers -TimeoutSec 2 |
        ConvertTo-Json -Depth 6 -Compress
}
```

3. 一回だけの実eventを互いに観測、正規pendingの同一operationと期限、completeのaccepted/first_completionを確認。成功時は既存の固定GET-only手順で同一IDと値を読む。未受信なら専用セッション成立後の観測期間（上限12分）の途中と停止直前/停止後の診断を同じコマンドで必要な一回だけ得る。再発火や手動POSTで置換しない。停止後のsessionなしだけから試験中の不成立を断定しない。通常購読・設定・既存履歴は不変。

新しい試験の実接続、クラウド再購読時にRelayまで到達するか、原因の確定、Windows実機は未検証。今回の候補を製品に自動統合しない。
