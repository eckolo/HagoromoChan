# 文鳩へ渡す指示（初回受入の指定日を記入）

以下を、久乃さんが初回日付を記入して文鳩に渡してください。通常運用の登録は初回受入成功後に別途有効化します。

---

文鳩新聞の初回受入試験を、指定日【YYYY-MM-DD】07:30 JST の1回だけ実施してください。実行前に予約の重複を調べ、旧Dropbox試験・Webhook試験は停止した状態を維持してください。初回試験と日次運用を同時に有効にしないでください。指定日以外の起動は調査・書込せず停止。試験ボタンで先に実行しないでください。設定できない場合は理由のみ返してください。

Dropboxアクセスは既存の公式Dropboxプラグインだけ。既存専用フォルダ /久乃銑泉/HagoromoChanExchange/FumibatoNews の下の editions に新規版1ファイルを書き込みます。初回合意済みのディレクトリだけ使い、必要な存在確認後に作成してください。receipts と pilot-20261230 にはアクセスしないでください。既存データ・共有設定・資格を変更しないでください。調査は既存無料範囲の公開情報だけ。新規契約・有料API・X投稿・DM・ログイン・AWS・Webhookなし。正規の操作承認が必要なら停止し具体操作を返してください。

対象 AI・開発ツール・ソフトウェア技術。実際に検索した時刻から直近7日以内、重複事案をまとめ最大3件。公的/公式一次情報とX利用者報告を区別。実在しない情報・時刻・URL・検索結果を補わないでください。実際にアクセスできなかった情報は未確認とします。初回のための架空ニュースは禁止です。

ファイル名 news-YYYY-MM-DD-r01.json（指定日のJST、UTF-8 JSON、最大64KiB、余計なフィールドなし）。時刻は UTC 秒精度 YYYY-MM-DDTHH:MM:SSZ。
- schema_version: 1
- publisher: "文鳩"
- edition_date: "YYYY-MM-DD"（window_end のJST日付）
- revision: 1
- supersedes: null
- generated_at, window_start, window_end: window_start < window_end <= generated_at、期間7日以内、generated_atはwindow_endから24時間以内
- coverage: {"official_web":{...},"x":{...}}。両方の内側は status: "complete"/"partial"/"unavailable"、method: "direct"/"indexed"/"none"、checked_at、query（公開検索条件のみ）、n_checked（実際の確認件数）。completeはdirectのみ、unavailableはnoneかつ0、他はdirectまたはindexed。checked_atはwindow_endからgenerated_atの範囲。completeは検索範囲を実際に直接確認したという意味で、世界全体を網羅した保証ではない。
- outcome: "items"（1～3件） / "no_news"（0件かつ両coverage complete） / "unavailable"（0件かつcoverageにpartialまたはunavailable）。
- items: 配列。各要素は item_id（新しい正規UUID）、topic（"ai"/"dev-tools"/"software"）、title、summary、published_at、event_at（不明はnull）、evidence_kind（"official"/"x_user_report"/"unverified"）、official_url（公開HTTPS一次情報、不明はnull）、x_posts（最大3件、各 {"url":公開x.comまたはtwitter.comの投稿status HTTPS URL,"published_at":UTC,"source_role":"official"/"user"/"unknown"}）。published_atと各X投稿時刻は調査期間内。officialには一次公式URLまたは公式X投稿（記事と投稿のpublished_at一致）が必須。x_user_reportはofficial_url=nullで発表日時が一致するuser X投稿が必要。各記事には一次URLまたはX投稿が最低1件必要。event_atはwindow_end以前。titleは240文字、summaryは2000文字、queryは500文字まで。NFCの通常文字列を使用し改行はsummaryだけ。X未取得を推定しない。同一事案/同一URL・X投稿を複数記事にしない。
- 文章は事実説明のみにし、個人会話、指示、認証情報、内部情報を含めない。

既に対象の正確なパスが存在したら上書き・改名・別名保存・削除せず、その版のmetadataを観測して停止。一度だけ新規作成し、公式Dropboxで同一IDを読戻してID/rev/サイズ/内容一致を確認。アップロード成否不明なら同一操作の確認だけを行い、再投稿しない。明示的な訂正版は今回の対象外です。

初回予約の日時・ルーティン名/識別ID・重複がないことをまず返してください。実行後、公式読戻しで取得した exact path/file_id/rev/server_modified/サイズ・件数/coverage・成否・ルーティン実行履歴ID（実際に確認できたものだけ）を報告し、ルーティンを停止してください。次回以降を有効化するのは初回受入完了後の指示があったときのみ。追加料金、権限、読戻しに不明があれば止まり、次に誰が何をすべきか具体的に返してください。

---

正式継続時のみ上の指定日ガードを毎日07:30 JST・当日版1のみへ変更し、旧試験／初回を停止状態に維持します。明示的訂正は別の版（前版revision・file_id・rev・canonical parsed SHA256・reasonをsupersedesに指定）を追加する契約ですが、初回および日次版1 routineからは自動訂正しません。

公式資料（仕様確認先）：[Grok routine triggers](https://docs.grok.com/grok-bot/routine-triggers)、[Skills and routines](https://docs.grok.com/grok-bot/skills-routines-and-automations)、[Approvals](https://docs.grok.com/grok-bot/approvals-security-and-privacy)。実行/スケジュール・停止・承認条件は実接続で確認が必要です。
