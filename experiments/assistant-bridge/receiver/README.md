# 専用受信プロセス候補（C 接続前）

[合成契約 B](../README.md) を、HagoromoChan と同じ .NET 10 / ASP.NET Core / SQLite の独立アプリに移植し、MCP transport に公式 SDK を採用した。実ユーザーデータを扱う正式版ではまだない。既存 Relay、Contracts、Launcher、会話DB、OpenAI Secure Tunnel、ユーザーPCの構成への依存・変更はない。B の Python は独立した契約検査として残し、C# を Windows 実行候補とする。

## 依存・起動境界

- [公式 C# SDK の HTTP transport](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/transports/transports.html)、[NuGet 2.5.0](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore/2.5.0)。新規プロジェクトのみ `ModelContextProtocol.AspNetCore=2.5.0`、現行 Relay と同じ `Microsoft.Data.Sqlite=10.0.15` を完全固定し、推移依存も `packages.lock.json` を Git に保持する。SDK の Extensions 11.0.1 系は独立プロジェクト内のみ。既存製品の依存版には一切変更なし。
- 同じ独立バイナリを role 別プロセスとして起動。Bot は `127.0.0.1:48733/mcp`、Dot は `127.0.0.1:48734/mcp`。既存 48732 は使用しない。指定ポートの占有時は停止し、転送先の自動変更や代替ポート公開はしない。既定では listener を開始しない。role ごとのローカル排他 lock と、実際に認可された role の tool だけを SDK に登録する。
- Kestrel は IPv4 loopback・HTTP/1、16同時接続、5秒ヘッダ制限/10秒keep-alive、8 KiB本文、240リクエスト/分の有限枠。構成源は明示インメモリのみ。URL/Proxy/appsettings 由来の追加 endpoint を設定しない。正確な raw path と Host、Origin 無し、POST のみ、JSON の重複や深さ・引数スキーマを検査。未知 tool/route/method/版/セッション等は処理しない。
- SDK の wire は stateless Streamable HTTP。実測した legacy 2025-03-26/06-18/11-25 と modern 2026-07-28 を許容。旧初期化時に SDK が自動広告する logging は認証済み legacy の level 指定のみ許容、ログ出力プロバイダを持たず、現代版では拒否。通常の `Accept: application/json, text/event-stream` で単発 POST 内 SSE を返す。JSON-only Accept は実測406、別の古い /sse・/message や GET stream は拒否。正式 Grok connector がこの transport を受け入れることは未確認。エラー時に許可範囲を広げたり別の外部経路へ自動再送したりしない。
- Bot get は readOnlyHint=true、submit は **readOnlyHint=false**。write を read-only と偽らない。Dot の3 tool と Bot の2 tool は独立期待集合で一覧・引数・実呼出しを検査。同じ SQLite は専用 request/result/outbox のみで、任意ファイルや会話・資格の参照 tool、outbound sender を持たない。

## OS 資格・データ・停止

Windows の実行時は `%LOCALAPPDATA%\HagoromoChanPartnerBridge` のみに専用 DB と role lock を置く。新規ディレクトリは現在の Windows SID と LocalSystem のみ FullControl になる ACL を設定し継承を切る。既存ルート・DB・lock・起動時SQLite sidecar の所有者/ACL/ファイル種別/reparse を検査、不一致なら停止する。接続ごとにルート/DBを再検査する。SQLite テーブルを勝手に初期化しないよう schema version を検査し、自動削除しない。起動/再起動で既存結果を保持する。ローカル検証では UNIX 0700/0600 と厳密なパス境界を使用した。**Windows の ACL 適用/owner/lock/ローカル動作は実機未確認であり、公開前の別条件**。同じ Windows ユーザー権限で動くプロセスのロール分離は tool/auth/port の境界であり、任意コード実行を許した場合の OS サンドボックスではない。ローカル管理者/現在の本人は信頼主体。実ニュースやより広い情報を扱う前に必要なら専用OSアカウント分離を検討する。

grant は role ごと別の32 random bytes の小文字16進 secret を入力。受信に必要なのは照合だけなので DB には SHA-256 digest（32 bytes）と role/世代/期限/有効状態のみ保存。平文 secret を設定ファイル・ログ・コマンド引数・会話・Git・連携先に渡さない。digest は bearer として受理しない。固定長一定時間比較に加え、台帳のトランザクション内で世代と期限を再検査。過去 digest の再利用（他 role 含む）を拒否し、有限256件で停止。試験用 grant は2時間、要求は30分、一回の有効依頼、台帳128件。永続運用の期限/更新方式は試験成立後に別決定し、毎回の依頼ごとに鍵を発行しない。

`rotate` は Windows の対話コンソールでのみ、マスクされた入力から digest を計算して atomic に置き換える（旧 grant は即失効；新世代で listener を明示再起動）。`stop` は role grant を失効、既存処理はトランザクション境界で拒否、listener は0.5秒間隔で失効/期限/世代を確認して停止。Ctrl+C はそのプロセスの終了のみ（grantの失効は `stop`）。他 role・既存 SSP には触れない。イベント outbox は DB に原子的に保存するが配信は未実装。Webhook送信も未実装。ローカル owner の C 合成準備/読戻しコマンドは外部 Dot 登録を証明しない。

ローカル試験コードは別実行ファイルのみ任意の一時 fixture 路を使用。本番候補 entry point にはそのモード・実依頼・公開・任意path/port・資格の引数指定を設けていない。SQLite には暗号化を追加していない（合成データ＋OS ACL 限定）。将来の外向き webhook の URL/鍵は照合 digest では利用できないため、別に Windows DPAPI CurrentUser/資格管理を設計・検証する。既存 Tunnel credential は流用しない。

## ローカル検証（公開不要）

```sh
dotnet restore experiments/assistant-bridge/receiver-checks/PartnerBridge.Checks.csproj --locked-mode
dotnet build experiments/assistant-bridge/receiver-checks/PartnerBridge.Checks.csproj -c Release --no-restore
cd experiments/assistant-bridge/receiver-checks
python3 -B -m unittest -v test_receiver
```

Python 3 / OpenSSL（模擬TLS証明書作成のみ）が検証側に必要。Windows 本体には Python を追加する方針ではない。検証用の別 exe は配布しない。環境に応じて DOTNET_EXE で検査に使用する SDK 実行ファイルを指定できる。検査では合成の鍵・物理一時DB・別プロセス・TLS終端の模擬だけを使用し、実利用者設定/外部 URL に到達しない。リンク先の証明書テンポラリは検査でのみ信頼し、OSルート証明書には登録しない。

16件すべて合格（Git固定版 9ca1480afe16184bd5d6751a5b1877fdf2961c51、初期化後の羽衣ちゃんのコンピュータで公式 .NET SDK 10.0.405 を配布元 SHA-512 に照合して再構築。lock付き restore/Release build 0 警告・0 エラー、実検査34.806秒。検査前後の16 blob 全一致、残存 listener なし）：両roleの旧/modern discoveryと実 SDK 呼出し、write注釈・相関digest・厳密な3項目本文、許可外path/role/host/origin/入力、失効/鍵再利用拒否/片側停止、権限と排他、outbox atomic rollback、restart/unknown claim、ログの非機密性、TLS trust/acceptanceと失敗、ローカルownerの非公開合成準備・読戻し。JSON-only Accept 406 の互換性制約も明示検査。実Grok/公式外部TLS終端/Dotイベント/Windows ACL は検査対象外。

## 正式 C 試験に進む場合（未実施、手順案）

1. **先に本人Windows内のループバック自己検査（鍵の入力・clipboard操作不要）**。固定Git版を使用し、`dotnet restore experiments/assistant-bridge/receiver/PartnerBridge.csproj --locked-mode`、`dotnet build experiments/assistant-bridge/receiver/PartnerBridge.csproj -c Release --no-restore`、専用ディレクトリの所有者/継承/ACL と未知ポートが無いことを確認する。必要操作だけ一回案内する。ローカルの `status bot` 成功は所有者/ACL/DB検査の通過を表す。既存 `status bot` が成功し構成済みであれば `dotnet <dll> self-test` の一回で以下の自動自己検査を行う。正常終了時 listener は停止し、実grantを構成しない。公開は別承認まで行わない。以下の例の dll は `experiments/assistant-bridge/receiver/bin/Release/net10.0/PartnerBridge.dll`。
2. 正式C（PC入口を選択・公開条件を合意したときだけ）の新規 Bot grant は [HTTPS境界案](./https-boundary.md) の別gate。通常の `rotate bot`（2時間）は残すが、C合成一回向けに既存有効grantを上書きしない30分 `grant-manual bot`（マスク入力）と `grant-copy bot --dummy-confirmed`（Windowsの項目内除外・安全なclear成功後のみ有効化）の選択肢を用意した。後者は事前の非機密 `clipboard-dummy` を実機確認してから、明示して選択する。OSの履歴/同期グローバル設定変更、平文出力/引数/ログ/実秘密のチャット共有はしない。Dotの正式キーは C で登録しない。
3. `dotnet <dll> serve-local-probe bot` のみ起動。本体はローカルで待つ。C 一件の既知合成要求は `dotnet <dll> probe-prepare dot` により本人のローカル owner 管理から用意できる。Dot grant が現在ない場合は外部から使えないランダムdigestの有限grantを明示準備し、有効grantを上書きしない。Botへ渡すのは新規 request_id のみ（応答トークン/input_digestを先に教えず get の証拠にする）。期限後は再送・重複登録しない。
4. [外部HTTPS境界案](./https-boundary.md) の全gate（既存の使用可能なHTTPS、または ngrok Free の本人確認、機密ログ無効、Botのみ固定、費用なしの範囲）を満たしてから一回限り正式接続を検討する。実際の公開/登録は現在未実施。
5. Grok Bot のカスタム connector（Remote HTTPS, 固定URL `https://<assigned-host>/mcp`, Authorization: Bearer の値を secure headerから）を一回だけ追加。正規 connector の認証/initialize・discover/list を観測。Bot からは get と submit のみを使い、事前作成 request_id から get した実内容に基づく pong を一回保存する。承認要求を回避せず、実run_id/開始終了/承認の有無を記録。ルーティンでの write 挙動は別確認。
6. `dotnet <dll> probe-read dot <request_id>` で本人ローカルから結果・outbox ID/digest の独立読戻しを行う。ローカルの結果は合成のため必要時のみ報告可（秘密不要）。HTTP acceptance/SDK response/Bot run/DB結果/Dot イベントは別判定。
7. `dotnet <dll> stop bot` と外部プロキシ停止、既存試験 connector の停止/失効を確認。必要なら local の `stop dot` も実行。本人は毎依頼でURL/keyを設定し直さない構成を目標とする。D の正式な OpenAI 側入口、専用イベント・same SSP thread、外向きwebhook、長期運用・Launcher連携は別gate。今回のC候補を使ってAWSや既存Relayを変更しない。

## 一回限りの Windows ローカル自己検査

本人Windowsの初回 `build/status bot` 成功・48733/48734未使用の報告を受け、これ以降の確認のための正式鍵/clipboard手入力を取り消す。新しい `self-test` は既存 private root/DB の所有者・ACL、実grant未有効、管理・両role lock、両固定ポート未使用を前提とする。既存有効grantまたは使用中ポートなら何も上書きせず停止。自己検査中に実DBのgrant・request/result/outbox を変更せず、実DB fingerprint が前後で一致したことを確認する。

1. 毎回 private root 内に UUID で新規専用一時trialディレクトリを作成（Windows現在SID/LocalSystemのみ）。本体の通常実行経路は固定された実DBパスだけなので一時trial DBから再起動しない。実用キーと無関係な内部CSPRNGの短命Bot grant（75秒、ハッシュのみDB）と外部bearerの無い短命Dot digestを生成し、一時DBのsynthetic要求一件を登録する。
2. 一時Bot listener が正確に127.0.0.1:48733のみ起動、Dot port48734は未使用。実HTTP（ループバック固定、proxy/redirectなし）により無認証401、認証付きmodern discovery/list（正確な2 tools/readOnly注釈）、Dot専用tool403、get→submit→同じrequest/result/digest、物理DB/outboxの3項目を自己照合する。秘密・照合トークン・実データを出力・引数・clipboard・外部へ送らない。結果JSONは成否、HTTP code、tool数、cleanupの真偽のみ。
3. 全体45秒の試験時間上限、通信5秒、停止/破棄は各5秒制限。正常時/失敗時/timeout は finally で両trial grant を失効・listener停止・今回の一時DB削除を確認。強制プロセス終了ではOSがlistenerを閉じる。残り得るのは孤立した専用一時trial（75秒短命、通常CLIから再利用不可）だけ。実DBに有効状態を残さず、再始動・自動再試行なし。既存の孤立trialを勝手に読み/削除しない。成功以外はエラーを報告する。

利用者Windowsでは `dotnet <dll> self-test` だけが今回の追加操作。取得鍵・入力操作・公開・外部接続・clipboard設定変更は一切不要。実Grok接続の資格と公開操作は別承認。試験用keyをGrokに渡さない。

Git固定ソース `fb61e2a6a3423efccaefe2b8990d7f4bf1f17965` を初期化後の羽衣ちゃんのコンピュータで復元。公式SDK10.0.405のSHA512照合、locked restore、Release build 0警告/0エラー、B 33/33（1.321秒）とC 21/21（38.207秒、既存16＋自己検査5）全合格。復元・検査後20 blobがGit一致、残存検査プロセス無し。自己検査5件は成功/秘密非出力/実DB変更なし、両role既存grant拒否、両port使用拒否、timeout cleanup、強制kill後の短命trial非再利用を独立に検証した。固定Windows実機での自己検査は本人の実行待ちであり、正式外部接続は未着手。管理/両roleの固定lock marker（空ファイル）が新規作成される場合があるが、有効な実grantや listener を残さない。


固定ソースを使用する際の手順例（リポジトリルート、既存の未保存変更がないことを確認してから）：

```sh
git fetch origin
git switch --detach fb61e2a6a3423efccaefe2b8990d7f4bf1f17965
```

```powershell
$proj = '.\experiments\assistant-bridge\receiver\PartnerBridge.csproj'
dotnet restore $proj --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
dotnet build $proj -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
dotnet '.\experiments\assistant-bridge\receiver\bin\Release\net10.0\PartnerBridge.dll' self-test
if ($LASTEXITCODE -ne 0) { throw 'Self-test failed' }
```

## Windowsの正式C向け一度だけの資格入力候補（Windows native 未検証）

本人Windowsから `self-test` の全項目pass報告を受領済み。以下は正式CをPC入口で実施することを選んだ場合にだけ必要な別操作。AWS側に切り替える場合、PCの待受/トンネルを移植しない。安全な入力補助は静的headerを正式に選ぶ環境でのみ使える。JWT/OAuth等を採用するなら既定の正式認可から進める。今回実鍵の発行、ngrok等の導入・公開、Grok connectorの登録は行っていない。

- `grant-manual bot`：既存パスワード管理ソフトの直接auto-typeまたは手入力で、CSPRNG 32 bytesの小文字hex64桁をマスク入力。Grokの正式secure fieldにも本人が入力する。新grant30分、現有効Bot grantがある場合停止。既存 `rotate bot` のマスク入力・2時間動作は維持する。clipboardは呼ばない。
- `clipboard-dummy`：非機密のランダムdummy markerだけを扱う。Windows10 1809+・本人対話コンソール限定で、COPYを明示入力して初めて現在のclipboard項目を置き換える。全体設定は変更しない。非機密markerだけをローカルエディタに貼って確認し、履歴がすでにONならWin+Vでmarkerが無いことを確認（OFFなら有効化しない）。必要なら同期先の既存機能で非混入を確認（設定は変更しない）。60秒以内にREADYを入力または時間切れで自身の項目のみclear。通常は `status:"dummy_checked",clear:"cleared"`。別の非機密項目で置き換えてからREADYを入力する別確認では `clear:"replaced"` となり、その別項目は残る。dummyでも受付・消去が確認できない場合、本物のcopyルートを選ばない。
- `grant-copy bot --dummy-confirmed`：上の非機密実機試験を本人が確認済みで、Grokの安全なheader入力欄を開き（未Save）、正式Cの承認条件が揃ったときだけ選ぶ。COPYで現在の項目を置き換える。内部のCSPRNGから生成し、Windows公式監視除外形式（3形式）をOpenClipboardの同一排他lock内で全て先に設定/読戻し検証後、`Authorization` の値として `Bearer ...` を配置。実資格は表示/argv/ログ/平文ファイルに載せない。Paste後に未Saveのまま戻り60秒以内にREADYを入力。所有HWNDとsequenceが同じで除外形式も維持された場合だけclearし、**clear成功かつ本人READY後に限って** 新grant（30分、SHA256 digestのみ永続化）を有効化する。所有変更/同owner sequence変更/lock失敗/設定失敗/timeout/例外はgrant発行中止。別項目を読まず消さない。発行前にプロセス強制終了なら一時clipboardの秘密に対応する有効grantは存在しない（OSの現在項目が残ることはあるため、改めて別の非機密項目で置換する）。実grant有効化後は既存tokenを保存せず、管理側 `stop bot` で失効する。第三者clipboard監視からの保護は保証しないので、直接入力を安全側の選択肢として維持する。

この追加候補のWindows Native clipboard操作そのものは未実施。モック検査とWindows実機dummy検証の成否を別扱いとする。固定版からB/Cの回帰を実行してから本人へ渡す。実データ・資格・外部公開なし。
