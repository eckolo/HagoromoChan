# C 外部 HTTPS 境界と正式接続の確認表（まだ公開しない）

## 推奨

本人が既に管理する固定 HTTPS 終端があるならその専用ルーティングを用いる。なければ、個人用途の単発合成試験には ngrok の無料付与 dev domain が候補。公式 [Free limits](https://ngrok.com/docs/pricing-limits/free-plan-limits) では固定の割当 domain、月20,000 requests / egress 1 GB、オンライン枠、HTTPS終端の範囲が説明されている。追加サービス登録・本人アカウントの利用条件・料金発生有無・枠は実使用前に確認する。課金、クレジットカード登録、独自ドメイン購入、TCP/TLS専用有料endpoint、ルーター開放、AWSは行わない。Freeの条件に合わなければ公開せず別案を検討する。固定URLは起動停止で変えず、依頼ごとに再設定しない。

```
Grok Bot custom Remote HTTPS connector
       → https://割当済みの専用host/mcp (TLS certificate, exact host/method/path)
       → 専用agent/reverse proxy (唯一の上流)
       → http://127.0.0.1:48733/mcp [Bot process: get/submit only]
                     ↕ 専用SQLite (合成要求、結果、無本文イベント)
       → http://127.0.0.1:48734/mcp [Dot process: create/status/result_get only]
           Dot と正式 OpenAI の接続は D で独立の connector/tunnel/鍵を許可。
```

現行 SSP Relay 48732 または既存 OpenAI secure tunnel のアドレス/認証/ヘッダ/設定を ngrok に流用しない。公開プロセスの上流を Bot port に固定する。Dot port を一緒に転送したり、経路を client query/path/Host で選択させたりしない。loopback 側の role Bearer と認証・grant寿命は独立。実 C の初期操作はローカル owner が作る合成要求一件だけで、Dot 外部 connector は未設定とする。

## HTTPS 終端の必須条件

- 認証前でも無効の route/status を返せるが、backendは指定一つだけ。公開側で Host・HTTPS・POST・raw path `/mcp`（queryなし）を検査、Origin/session/encoding/duplicate auth を拒否。Host を `127.0.0.1:48733` に書き換える。任意 forward URL、不用意な URL rewrite や redirect、legacy SSE 別エンドポイント、新規 subscription は設けない。通常の Streamable HTTP の POST 内 SSE を変形しない。
- [ngrok CLI](https://ngrok.com/docs/gateway/agent/cli)、[HTTP endpoint / Host rewrite](https://ngrok.com/docs/gateway/endpoints/http)、[request variables](https://ngrok.com/docs/gateway/traffic-policy/variables/req)、[deny](https://ngrok.com/docs/gateway/traffic-policy/actions/deny)。隣の `ngrok-bot-policy.example.yml` は **未適用** の雛形で、予約の .invalid host により未設定状態を拒否する。正式 host のみ差し替え、本人のFree枠でポリシーを検証する。将来のコマンド案は `ngrok http http://127.0.0.1:48733 --url https://<verified-assigned-host> --inspect=false --traffic-policy-file <approved-policy>`。実際の CLI option/agent version を公開前に照合し、エラー・予期しないhost・変更・課金があれば停止する。ポリシーと設定には bearer を書かない。
- [What data can ngrok see](https://ngrok.com/docs/gateway/security-dev-productivity/what-data-ngrok-can-see)、[HTTP Traffic Inspector](https://ngrok.com/docs/obs/traffic-inspection/http-requests)、[agent local inspect](https://ngrok.com/docs/gateway/agent/web-inspection-interface)。HTTP/S agent endpoint は通常 edge でTLS終端し、provider がリクエスト平文を見得る。Full Capture は header/token/body を無編集保存し得るため、**dashboard Full Capture OFF・local inspect OFF・ヘッダ/本文を出す log export無し** を確認できない場合は公開しない。TLS終端providerとGrokの双方が試験用短命grantを取り扱うことを理解し、C は合成 ping/pong のみ。TLS証明書の検証を無効化しない。実情報の収集・保持期間/秘密運用は追加評価が必要。
- [Grok MCP support](https://docs.grok.com/grok-bot/mcp) の公開エグレスIP一覧は補助境界候補。実環境で公式IPを新鮮な状態で照合し利用可能であれば範囲制限を追加する。なければ理由を記録し bearer を必須にする。IP、Bot名、User-Agent を本人IDや認証代替にしない。公式 [computer and apps](https://docs.grok.com/grok-bot/computer-and-apps) の Remote HTTPS/custom headers の安全入力で一回接続。同一アカウントの別Botから利用できる可能性があるため、専用grantが知るのは合成一件のみ；文鳩名だけではアクセス制御しない。
- 想定する mutually supported 版と `Accept: application/json, text/event-stream` を実観測し、対応しない場合は拒否・実測記録まで。SDKの実測ではJSON-only 406、Streamable HTTPのPOSTレスポンス中SSEは成功。Grok routineの actual client/headers/streamable read/write/approval の合否は別。古いGET SSEや不要な外部公開を追加して回避しない。

## 現段階の証拠と残りのゲート

ローカル mock TLSで一時自己署名証明書のみを明示信頼し、HTTPS→固定Bot upstream の discovery・read→write→Dotのローカル読戻し、wrong role token、route/host/origin、未信頼証明書拒否を実測した。これは実 ngrok CEL policy の適用・ngrok が返す header/SSE/edge traffic・Grok connector の正式利用の証拠ではない。Windows ACL/ローカル起動の確認、本人の固定HTTPS提供元/Free枠/ログ設定、正式 connector の handshake、実行履歴と承認の有無を各ゲートとして確認する。

Grok MCP公式資料は readOnlyHint=true の read はクリックなし、write calls は直近のユーザークリックが必要と説明している。WebHookルーティン固有の条件・例外は未測定であり、一回の実試験で確認する。**partner_result_submit は書込なので readOnly として広告しない。** 自動実行に手動承認が必要なら次の2案を比較する:

1. 専用 get/submit を正規承認付きで使う。自然な本人の承認が毎回必要なら、本来の「毎回本人の入力を要求しない」という目的には未達。承認操作を代替・回避しない。
2. Bot専用MCP を read-only get のみの構成に変更して（submit tool は登録しない）、すでにAで一回のWebhook→既存公式Dropboxプラグインの合成書込が独立照合できた正規経路を結果返送に使う。同じ request_id/result_id/input_digest/期限を持つ専用フォルダの一件新規結果を受領・原子的に取り込む別検証が必要。既存の許可されたコネクタの動作を使うのであって、承認を偽装しない。実際に同一routine内で read MCP→公式Dropbox write の組合せが承認なく可能か未確認。本体MCPの自動writeと二重で実行しない。Dropbox結果を D の専用イベント受領に接続する場合も別の正式実装・照合が必要。

Cの正式接続承認までは、専用アプリ/仮想TLSのローカル検証、文書と固定Gitだけ。新規登録、URL発行、本人PC操作、既存正常稼働SSPやTunnel設定変更、購入、アカウント登録は行わない。

## 正式なconnector資格の安全な初回設定（自己検査とは無関係、未実施）

Windows全体のclipboard履歴・同期を変更する手順は採用しない。今回の `self-test` では実鍵生成・表示・入力・clipboard操作を一切必要としない。正式Grok接続時に別の短命grantを一度だけ設定する方法を本人と選択する。

- clipboardを使わない候補を優先する。信頼済みpassword managerが対応していれば CSPRNG 32 bytesを小文字hex64桁で生成し、本人の操作でマスクされたローカル入力とGrok secure header/secure secret cardに直接入力（自動入力機能/手入力）。**[Grok Vaultとsecure sign-in](https://docs.grok.com/grok-bot/vault)** と **[MCP static Bearer/custom headers](https://docs.grok.com/grok-bot/mcp)** を参照し、普通のチャット・Shell command・ログ・ファイルに秘密を貼らない。実クライアントで当該秘密欄が安全入力になっていることを見てから進める。
- Microsoft公式の [Win32 Cloud Clipboard and Clipboard History Formats](https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-formats#cloud-clipboard-and-clipboard-history-formats) は、同一clipboard itemへ `ExcludeClipboardContentFromMonitorProcessing` または両方の `CanIncludeInClipboardHistory=DWORD(0)` / `CanUploadToCloudClipboard=DWORD(0)` を指定してOSの履歴・同期から除外できると説明している。[WinRT ClipboardContentOptions](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.clipboardcontentoptions) と [SetContentWithOptions](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.clipboard.setcontentwithoptions) でも Windows 10 1809以降、`IsAllowedInHistory=false` / `IsRoamable=false` を項目別指定できる。これらは全体設定を変更しない。将来この方法を選ぶ場合はWindowsで**非機密のダミー item**により設定の成立と貼付後の選択的clear・履歴/同期の非混入を検証してから、専用最小UIで明示的に一項目だけ扱う。クリップボードが使用中など設定失敗時は秘密を載せない。第三者clipboard監視、OS以外の履歴ツールの捕捉までは保証しない。今回実装・実行しておらず、実秘密には使用しない。


### PC経路を採用した場合の正式C試験手順（候補、公開未実施）

1. 本人の既存固定HTTPSまたは無料割当domainと利用条件・初回コスト、TLS安全性、capture/log 無効を確認。利用枠や支払/アカウントの判断、公開についての本人の合意がなければ、ここで止まる。ngrok以外にAWS側へ切り替える判断となれば、既存 AWS pilot 候補/正式認可を別評価し、PC入口は開始しない。鍵の安全な受渡し方式は静的headerを選ぶ試験に限り利用する。
2. Windows自己検査の成功報告は受領済み。PC経路かつclipboard方式を選ぶ場合、先に `clipboard-dummy` の非機密試験だけ行う。Win+Vは既に有効な場合のみ確認、設定を変更しない。READYでexact-owned clear、別項目コピー時はその項目が残ることを確認する。Native試験不成立・第三者によるclipboard監視が懸念なら `grant-manual bot` の直接入力/信頼済みpassword manager auto-typeに切り替える。
3. Grok正規Remote HTTPSの安全なheader入力が利用できると確認してから、新しい短命Bot grantだけを設定。`grant-copy bot --dummy-confirmed` ではCOPY、Authorization value欄へ貼付して未Save、READY、消去成功・grant発行を確認。プログラムは所有変更した別項目を消さない。未Saveの入力欄を確保できない/Save前に自動接続されるUIなら、clipboard方式で無理に続行せず、`grant-manual bot` によりローカル受信を先に準備する。失敗・取消時は grant 発行なしで終わり、必要に応じて欄から古い値を消す（再送なし）。資格・氏名・秘密の値を会話やログへ送らない。
4. `serve-local-probe bot` のみ起動（127.0.0.1:48733）。ngrok採用時は正式確認済みhostのみのpolicyを使い、dashboard Full Capture OFF、agent `--inspect=false`、ログ本文・header無し、唯一上流Bot port/pathを固定して一回起動。既存SSP/TunnelのURL/鍵/portに触れない。GrokのRemote HTTPS connectorを正確な一URLと安全なheaderで一回Save。想定外のhost、認証、version/JSON-only/SSE、課金・登録条件で止まり、迂回せず結果を確認。
5. `probe-prepare dot` の新規合成一件の request_id だけを文鳩に伝える。期限・grantの早い方より後に新規書込は不可。MCP list/get→一回だけ同じID・digestのsubmit、runとwrite承認の有無を観測。承認を求められたら正規の本人操作を待つか代替を別選択。readOnly偽装、二重送信、自動再試行なし。 `probe-read dot <request_id>` の正本DB/対応outboxを独立照合する。AのWebhookや別ファイルは再実行しない。
6. 終了は `stop bot` で失効、Bot listener停止を確認、外部proxy停止、正式connectorの試験用資格/接続の停止確認。必要に応じて `stop dot`。次のDは別gateで正式Dot入口・署名結果イベント、運用上の継続期限を決める。初回のみのURL/鍵設定で、毎回の手動貼付を必要としない運用を目指す。
