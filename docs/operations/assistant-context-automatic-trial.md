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
