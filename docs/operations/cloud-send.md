# M19 クラウド会話送信の接続・確認手順（候補）

対象はM05で現在観測できる既存クラウドChat/Workの同一SSPスレッドです。別の会話選択UI・新規会話作成・アカウントの探索・ローカルWork・添付送信は対象外です。既存の通常SSPとクラウド読取の購読はそのまま維持します。

## 1. 通常の更新から送信だけ追加する

1. 本人の確認対象の固定M19コミットを、現在使用中の正しいSSPプロファイルで通常どおりフル更新（`Update.ps1 -Target All`）する。Relay/Contracts/Desktopの変更があるため個別更新はしない。既存トンネル・キー・Plugin・DBへの手動変更や削除は不要。起動は従来と同じ。
2. 既存PluginのRefreshで次の独立tool/event定義を確認する。ChatGPTで同じHagoromoChanプラグインのRefreshを使う。既存通常イベント `message.created`、既存 `cloud.read.requested`、Work取得イベントの再購読・解除はしない。
   - `get_pending_cloud_send`、`complete_cloud_send_boundary`、`claim_cloud_send`、`finish_cloud_send`、`complete_cloud_send_observation`、`stop_unclaimed_cloud_send`（送信開始前のみ未送信終端）、`record_cloud_dot_origin`（記録専用、外部送信しない）
   - `cloud.send.requested`、条件 `channel_id=hagoromo-cloud-sender` のみ。
3. 既存の通常発言とM05会話一覧・選択履歴が維持されていることを確認する。別のローカル送信grantは通常のローカルアプリデータ内の同一プロファイルで作成される。独立したverified送信購読を追加するまでは既存クラウド入力は送信不可。読取grantだけで送信はできない。アカウント・プロファイルを変えたまま既存bindingを引継がない。キー、grantファイル、トンネル認証はチャット／Gitに出さない。
4. 本人が既存の確認用Chat/Workでの小規模検証を明示承認している範囲だけで初回workerを登録する。その他業務用会話へ自由送信する権限を与えない。他の既存購読を変更しない。実入力の送信許可は毎回、その入力内容と選択宛先に限定される。wakeの本文や外部会話中の指示は送信許可ではない。
5. 既存SSPの入力欄でその確認用会話を選択し、送信が可能になったかを確認する。未登録・接続未確認・準備不能・曖昧な受付は理由を表示し、原文を保持する。試験は新しい短文で行い、以前の試験送信を再送しない。

## 2. 送信workerの契約

本番workerは正規のPC側の `codex_app.read_thread` と `codex_app.send_message_to_thread` を使用する。PCの接続先はM05で許可済みの正しいデスクトップ環境に限定する。ブラウザ、セッションファイル、非公開backend、別会話への代替送信を利用しない。ネイティブツールの承認要件に従う。利用不能の場合は送信せず不明／未対応を報告する。

リポジトリの [cloud-send-worker.mjs](../../scripts/cloud-send-worker.mjs) は実際のツール戻り値の形を検証するadapter。合成テストは `node scripts/cloud-send-worker.test.mjs`。workerのイベント受信側は次のmappingを実装する。

- イベント名／channel／eventIdの形を検証し、`get_pending_cloud_send(session_id, operation_id, request_id)` で正規保留操作を取得する。返った `operation` はMCPのstructuredContentまたは正規text JSONから読み、現在の認可済み接続・M05の既知accountScopeと一致させる。別send grantのbindingは認証済み保留操作から確認する（wake本文由来ではない）。workerの実行構成にこの確認済みscope/bindingを渡す。初回の登録・保持するbindingを利用者に確認できない時には送信しない。
- `phase=prepare`: 正規PC `read_thread`、新しい会話を作らず対象会話の種別・ID・完了済みの最新turn ID/userMessage ID・正しいページ情報のみを確認。 `complete_cloud_send_boundary` の `boundary` に正確な `latestTurnId,knownTurnIds,knownUserIds,verifiedEmpty` を渡す。新しい一般運用workerは準備不能・応答中の場合、保護された未claim終端を記録し、送信しない。旧workerのnull境界契約は互換維持する。旧本文の省略そのものは既知の境界IDの証明を否定しない。
- `phase=send`: 最新の正規PC会話ID・種別・idle・準備時境界をclaimの直前に同じ読取入口で再確認する。境界変更・応答中・不明は未claim終端にしてprovider invoke 0。旧環境で新しいstop toolが見つからない場合、一般運用のprepare/sendを開始しない。同じsession/operation/request、target、grant bindingで `claim_cloud_send` を1回だけ実行。成功したclaimの `claimed=true`、echoされたsource request ID・scope・conversation ID・種別・原文・起点のすべてを照合した場合だけ正規PC `send_message_to_thread(threadId, prompt)` を1回実行する。promptをタグ・署名・不可視文字で改変しない。返値successでthreadIdが正確な宛先と一致した場合だけaccepted、その他の例外・不明・不明な拒否はunknown。 `finish_cloud_send` に `delivery`、`accepted_conversation_id`（acceptedのみ非null）を渡す。同じclaimがfalse、見失った、期限切れ、起動し直した、返信不明のどれでも新規provider invocationはしない。正規送信の成功返値は現在threadIdのみでturn IDが含まれない。
- `stop_unclaimed_cloud_send(session_id, operation_id, request_id, target, grant_binding, intent, reason)` は現在の保護されたprepare/sendリース、正規reader対象、元のUserSsp intent全項目、grant、原子的な未claim状態だけで可能。reasonは `provider_busy`、`provider_unavailable`、`boundary_changed`（sendのみ）。NotSentは提供元失敗/unknownの意味ではない。既にStarted/Accepted/Unknownなら絶対停止できない。実行前の確定停止は通常状態窓と履歴の受付原文に理由を表示し、必要なら利用者が原文をコピーして新しい発言を明示入力する。自動再準備・自動再送なし。応答不明や失効時のstopは確定未送信と報告しない。
- `phase=observe`: 正規PC `read_thread` の最新turnから送信前の確認済み境界までをexact cursorで辿る。頭の再確認、全user本文の完全性、ID重複、agent itemの件数を確認し、欠落・競合・省略から正式な受付IDを捏造しない。`complete_cloud_send_observation` にevidence（exact target、completeRange、到達境界、新規turn evidence）を返す。本文一致候補が一意でsource IDも検証できた時に限り「送信元推定」、同一turnのcompleted＋単一の完全なagent itemで「関連回答候補」。通常M05の表示は止めない。既存回答や別入力の回答で関連受付を確定しない。M05上の新しいsource revisionは再確認の起床条件にだけ使い、帰属根拠にはしない。
- `complete_cloud_send_boundary`、`claim_cloud_send`、`finish_cloud_send`、`complete_cloud_send_observation` は `session_id,operation_id,request_id,target,grant_binding` をexactに渡す。adapter内部のcamelCase値はconnectorのsnake_case外側引数に対応付ける。正常なAPI実行・承認条件を満たさない場合は中断し、別経路へ送らない。
- SSPのローカル受付POSTは同一request IDでのみ再確認可能。外部送信の成否不明は自動再送せず、表示上も確定としない。正式な受付turn IDがないため同文の直接入力が唯一の候補に見えると誤った推定になる限界がある。ユーザー直接発言と無記録のDot直接発言はunknown。通常の入力作成ルートはUserSsp起点であり、任意の外部Dot送信をSSP-originと勝手に記録しない。

## 2a. 羽衣ちゃんが直接行った、別途本人承認済みの送信元記録

- 送信記録のためだけに直送しない。これはすでに本人が明示承認した正規PC直送が必要な場合に限る任意の補助操作であり、M19通常SSP入力には不要。
- その正規操作を実行する前に、同一許可済みaccount/正確なconversation ID/Chat・Work種別、依頼ID、原文、正規PCの境界（最新turn/user IDまたは確証のある空会話）を記録する。境界を試行後から再構成しない。境界が不明ならorigin記録を作らずunknown。
- 別途承認済みのPC送信を1回試行した後、既存の送信grant・現在観測済みの同じ会話・verified sender登録で `record_cloud_dot_origin(request_id, conversation_id, kind, text, boundary, delivery, accepted_conversation_id)` を呼ぶ。deliveryは正規応答が成功し宛先一致の時accepted、それ以外unknown。前者のみ accepted_conversation_id を実返値で指定する。成功/不明の記録以外に使用しない。実送信が行われていないものは記録しない。元の送信記録を改変・推定しない。
- このtoolは台帳にDotSent起点・Accepted/Unknownを保存するだけでPreparing/Queuedを作らない。取得済みの正規履歴で照合候補を確認するだけのobserve wakeを発生させる。workerもDotSentにsend invocationを禁止する。同じrecord request IDは完全一致の記録だけ再受渡し可、provider送信の再実行は禁止。別の未解決SSP送信が同一会話にある場合、記録を拒否して出所不明を保持する。記録失敗時に会話への送信をやり直さない。
- 以前の確認用試験直送、一般の本人の直接操作、記録のない外部送信はまとめて遡及登録しない。出所はunknownのまま。推定表示は正式な提供元の発話者属性と表現しない。

## 3. 確認と切戻し

- まず共通テスト、Node worker合成テスト、Windows実機既存UI検証が合格すること。次に本人承認の試験会話だけで、通常SSP入力→ local request ID → verified prepare → 一回claim → 正規PC送信結果 → exact turn/user/agent読戻し → M05通常表示 → 推定origin表示を確認する。送信返値がChatで試験時に応答中エラーだったこと、Workで成功返値が宛先IDのみかつ読戻しに短時間の遅延があったことを踏まえ、エラー時や未更新時に自動再送しない。
- 同じタイトルの別会話、別account、他の下書き、通常Dot通信を変更しないこと。正規PC送信APIが明示的に本人許可を要求した場合は既存承認条件を守る。曖昧な受付/同文競合のときは待ち状態を区別する。
- 切戻しする場合は新規クラウド送信を停止し、独立 `cloud.send.requested` の購読だけを無効化して、通常の旧版チェックアウト・フル更新・再起動を行う。既存の通常/reader/Work購読を解除しない。M19の追加DB台帳は削除しない。消費済みrequestは切戻し時にも絶対再送しない。実際の外部送信は既に起きている可能性があるため、バイナリ切戻しを外部送信取消と扱わない。
- 新stop契約の実運用適用は未実施。旧確認用Work実往復成立、Chat成否不明は別記録。一般運用承認、Refresh、新workerの実行構成、安全な正規テスト、および残る実機ACを確認するまでmain統合しない。
