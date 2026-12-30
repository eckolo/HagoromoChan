# M81 合成 Webhook 一回送信クライアント

[設計](../../docs/design/assistant-bridge.md)に従う A の合成試験限定。製品や既存 Relay の起動/設定/購読を変更しない。まだ正式 webhook、Grok Free アカウントの登録可否、実行承認を確認しておらず、外部送信は未実行。実際のアカウントで Webhook 登録と正式ホスト名が確認できた後にのみ実行する。

- `Invoke-Probe.ps1` は PowerShell 5.1 以上向け。確認済み公式ホスト名を `-ExpectedHost` に指定し、公式 URL および key の現物はローカルの伏せ字入力で受け取る。コマンドライン、Git、チャット、receipt に認証情報を含めない。HTTPS 443、ホスト完全一致、userinfo/fragment無し。変更先へ自動 redirect しない。HTTP POSTの呼出しは一度のみ。
- 実行前に送信する合成本文とホスト名を表示し、利用者が SEND と入力した場合のみ送信。request_id は指定がなければ UUID を生成、token も生成する。expires_at は発行30分後。試行ごとに一つの receipt（既定は OS 一時領域の HagoromoChan-M81-webhook-probe.jsonl）を CreateNew で作成し、作成失敗なら送信しない。receipt が存在する試験を再実行しない。異なるファイル名を安易に指定して再送しない。
- 200 は `http_accepted`、200以外は `http_non_200`、接続結果不明は `unknown`。run_id として明示されたUUIDを4KiB以内のJSONから抽出できる場合だけ値を返す。本文・例外原文・鍵・URLは表示しない。結果の見えない試行は観測のみで再送しない。
- 公式Dropbox connectorから結果ファイルの存在・request/token・時刻・revを別途検証。HTTP 200やrun_idはBot完了・Dropbox書込みを意味しない。

## 再現検査

`Test-Probe.ps1` を実行。専用の fake HttpMessageHandler のみ使用し、実ネットワーク・鍵・サービスへの接続はなし。2026-12-30 JST、公式PowerShell 7.6.6 Linux x64 portableを作業領域に取得し、20/20 PASS。Windows PowerShell 5.1 実機は未実施であり、Grok 側実行も未実施。

テスト対象：HTTPS/host/port/ユーザー情報/fragment/ローカルIP拒否、6項目と30分期限、送信一回・本文/認証ヘッダ、HTTP 200と完了の区別、receipt秘匿、二重起動阻止、429/通信不明時の無再送、応答上限、不正鍵形式、製品用handler自動redirect無効。接続元・サーバ応答・Grokの実行承認の確認は今後の正式な合成試験。
