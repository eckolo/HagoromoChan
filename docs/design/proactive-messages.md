# 能動発言の仕様

Windowsアプリからの依頼に対する回答とは別に、羽衣ちゃんは同じ会話へ独立した発言を届けられる。能動発言はユーザーの依頼や返信待ちを新しく作らない。

## 2. MCP契約

| ツール | 引数 | 役割 |
| --- | --- | --- |
| get_context | request_id | 既存依頼の前後関係（当該依頼まで） |
| reply | request_id, text | 既存依頼への最終回答 |
| send_message | channel_id, message_id, text | 対応する依頼のない独立した発言を保存 |

`send_message` は書き込みツールとして明示し、readOnlyHint=false、destructiveHint=false、idempotentHint=true、openWorldHint=false（接続済み所有者の単一会話へ追記）とする。既存プラグイン／トンネルのアクセス権、ローカルBearer認証を維持する。channel_idは既存ストアのチャンネル（通常 hagoromo-mini）と一致させる。channel_idは認証情報ではない。実際のクラウド側呼出し元がDotであることをサーバー側で独立証明するものではないため、従来どおり所有者が接続・承認する単一チャネルの信頼境界を利用する。他会話へ送る権限は付与しない。

例（UUIDは1発言につき1つ生成し、結果不明時に同じ値・本文で再試行する）:

```json
{
  "channel_id": "hagoromo-mini",
  "message_id": "3c22452f-ef62-4bfd-b4c3-b5afbd4ce991",
  "text": "能動発言のテストです。"
}
```

入力message_idは非ゼロGUIDのD形式。本文は既存と同じ上限32768 UTF-16コード単位、空白のみは拒否。未知の引数、他channelは-32602。ID・本文不正はtool error。成功は永続化済みであることを示し、表示・閲覧・既読を意味しない。戻り値は channel_id, message_id（正規化した入力UUID）, stored_message_id（proactive_を接頭辞とする履歴ID）, sequence, stored=true。同じID・同じ本文は既存の記録とsequenceを返す。異なる本文は競合エラーとする。別IDの同文発言は別発言。通信結果が不明の場合に新IDを作らない。実際のツール呼出しの承認とクラウド側メタデータ更新は別途利用者が確認する。

## 3. SQLite・履歴との整合

schema version 2、既存messages/outbox/subscriptionのテーブルと制約は変更しない。既存のmessages.request_idはNOT NULLの相関キーで、ユーザー依頼の外部キーではない（outbox側は外部キー）。能動発言の行は次の構造とする。

- id = proactive_ + 正規化したUUID
- role = assistant
- text = 発言本文
- in_reply_to = NULL
- request_id = id（能動発言専用の内部相関キー。実際のユーザー依頼を作らない）
- sequence と created_at は既存InsertMessageで確定する。

従来のユーザー依頼IDはGUID、回答IDはreply_ + GUID。能動発言の内部相関キーはproactive_名前空間で分離され、同一生UUIDでも衝突しない。outboxに行を作らず、message.createdを発行せず、送信待ち・返信待ち件数を変えない。既存の未回答要求を回答済み扱いにしない。購読登録を自動操作しない。GetContextは実ユーザー依頼だけを対象とし、当該依頼までの時系列に過去の能動発言を含める。Windowsから能動発言に続けて返信する場合は、既存のin_reply_toでassistantの履歴IDを参照できる。導入時のスキーマに関する上記の記述は当時の設計。現行のアップグレードでは既存DB・発言ID・返信ペアを保持する。実データのロールバック／復旧にあたってDBを不用意に差し替えない。

## 受信と表示

通常返信と能動発言は共通の履歴・未読・受信演出を使い、いずれの発話者名も「羽衣ちゃん」と表示する。依頼との対応は内部に保持するが、発話者名や通常の表示で区別しない。対応する最終回答だけがその依頼を完了し、返信待ちを解除する。本文・宛先・題名・添付の共通契約は [会話スレッドの仕様](conversation-threads.md#羽衣ちゃんからの受信形式) を正本とする。再取得や初回履歴の読み込みを新たな到着として扱わない。中継の保存成功はアプリ表示・既読・通知の到達を保証しない。
