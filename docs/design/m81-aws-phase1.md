# M81 第1フェーズ：AWS最小構成による羽衣ちゃん・文鳩の合成往復

2026-12-30 JST、本人がAWS経由を選択。初手で大掛かりな改修をしない方針。同日追加指示：新聞配信はDropboxで完結するためAWSは双方向専用とし、一方向受領試験も対象外。未使用AWSアカウント・rootログイン・東京利用可を本人確認。以下の合成往復をオフライン実装し固定したが、実資源作成・外部登録・課金・秘密発行は別承認。管理用ID/MFA・予算等の確定は残る。

## 使用する先行資産

- AWS初期pilot: `1068dbf98ad86e05ded529a203604bc354f899c9`（実DynamoDB Local 35/35、東京CFN lint0）。
- modern MCP wire / legacy互換と任意Events: `f8d58e1783b4c303fa49154dc89af149664a4b1d`（57/57、東京CFN lint0）。この版の既存基盤を出発点とし、`EventsEnabled=NO`、`EventScheduleEnabled=NO`。実AWS未稼働。参照：[初期pilot](m81-aws-pilot.md)、[Events](m81-aws-events.md)、[実験原本](../../experiments/m81-aws-pilot/README.md)。
- [他アシスタント連携設計](assistant-bridge.md)：Aは合成Webhook一回のHTTP200と別経路Dropboxの8項目一致、Bot履歴・停止は本人中継報告。再送不要。B33/33、C21/21のローカル契約・Windows本人self-test成功を相関・認証・失効の先行証拠として使う。PC専用サーバをAWSへそのまま公開しない。

## 最小構成・境界

東京の専用HTTP API（役割別JWT経路）、専用Lambda 2（ARM128MB、予約同時実行1）、専用DynamoDB 1表、API/Lambdaの必要最小ログ（機密非記録、短期保持）、固定ZIPの一時S3 staging。既存JWT issuer/audience/subject/scope・feed限定IAM・合成限定・原子取引・初期Ingress閉鎖を再利用。Webhook秘密をDot側Lambdaだけが読める専用の保管手段は別途評価（例：Standard SSM SecureString）。外部Webhookは公式確認済み固定HTTPS宛、TLS検証、リダイレクト禁止、時間/サイズ制限、秘密ログ無し。公開APIは認証付きHTTPSのみ、匿名許可なし。

既存の一方向新聞経路（Bot publisher: publish_news_issue、Dot analyst: list_pending_news / claim_news_issue / commit_news_issue）は保持するが、本人の最新指示により第1フェーズでは一切使わない。新聞は既存Dropbox経路の別タスクであり、その実証を再実施しない。

第1フェーズは合成ping/pong一往復専用の別stack・別API・別表・別role、先行pilotの資源構成と安全契約のみ再利用する。新契約は無関係な新聞toolを含まない。実装候補：[専用実験](../../experiments/m81-partner-pilot/README.md)。

- Dot：partner_request_create / partner_request_status / partner_result_get。原子的に一件の合成依頼を登録し、同一依頼のWebhookを一回のみ発火。発火前にclaim/不明時観測限定の状態を固定。HTTP200は受付であり回答ではない。タイムアウト・成否不明も自動再送しない。
- Bot：partner_request_get / partner_result_submit。Webhookを受けてAWSから依頼取得、相関結果をAWSへ送信。Webhook本文は固定schema/kind/request_id/expiry等の最小情報のみ。実問い合わせや秘密を載せない。
- Dotは当該IDのstatus/resultの短時間明示回収、元のSSP会話に結果を返す。本人の都度コピー不要。ID/digest/役割/有効期限（試験依頼上限30分を候補）を確認し、同一結果再送は同一receipt、異なる内容・期限切れ・別role・二件目を拒否。result/outboxは原子的保存。イベントのoutbox記録は実配信の証拠にしない。自動起床・永続監視なし。

認証は別々の主体・クライアント・scopeを持つOAuth/OIDC authorization code + PKCEを第一候補とする。既存AWS authorizerとhandlerはiss/sub/aud/scope/expを検査し、aud必須。Cognito等の場合は実access tokenのaud/client_id/resource binding・scope・issuerと公式callback登録を事前に確認し、互換性を理由に検証を弱めない。静的Bearerが利用可能と未確認のChatGPT/Grok個別接続能力を断定しない。書込toolは正直な注釈、公式書込承認が必要なら所定の承認で停止し、無人成功を偽装しない。秘密をチャット・ログ・argv・Gitへ載せない。

## 工程と担当・gate

1. **本人の条件決定待ち。** 未使用AWSアカウント・root・東京を本人確認済み。root MFA登録状態、本人専用の管理用ID/MFA・費用条件・終了削除条件・正式OAuth方式を確定する。アカウント/権限操作・支払/契約・実秘密は今回未実施。
2. 条件受領後、羽衣ちゃんは認証選択・実施範囲・費用を更新し、実資源作成前に本人へ明示条件と最小手順を示す。認証方式未成立・費用不明なら作成しない。実接続の鍵をチャットで求めない。
3. 本人の追加方針により、羽衣ちゃんが既存pilotの最小差分を別専用実験としてローカル実装・テスト、Git固定（完了）。一件、役割境界、期限、原子保存、同一ID/digest、HTTP200/不明、外部発火なしのfake、署名/JWT・negative control・Events OFFのCFN・価格根拠を確認。実AWS、実Webhook、実資格なし。既存main/SSPを改変しない。
4. **実資源作成gate**：固定候補、実行アカウント/リージョンと権限、両接続の認証可否、見積と予算警告、保持期限と明示削除、担当・公式承認が具体的に確定してから実施。初回は実Ingress閉鎖、本人が必要な公式ログイン/承認だけ操作。羽衣ちゃんは権限・資源・費用設定、動作開始前の役割/JWT/endpoint発見、拒否挙動を確認。接続者は必要最小資格のみ。恒久資格/継続契約は別判断。
5. 限定Ingressを明示的に開くのは両者接続準備、書込みの公式承認、単発合成試験IDと実行期限（最長7日、依頼は30分以内）が確定してから。一方向新聞は実施しない。双方向は既知Webhookを一回、文鳩のget/submit、羽衣ちゃんのstatus/result、同一ID/digest/receiptと履歴を検証。失敗・不明は再送せず、GET等で観測だけ。未対応の認証/通信/書込承認は明示停止し、同一試験を勝手に別経路で代用しない。
6. 合成一件が完了、期限切れ、予算警戒、境界違反、予期せぬ承認要求のいずれでも新規発火停止。羽衣ちゃんと本人が担当接続のroutine停止・接続資格失効を確認し、閉鎖後に試験の専用資源/ログ/表・S3対象版・試験秘密/試験専用IdP等を承認済範囲だけ削除（他の既存資源は触らない）。残存・利用量/請求反映遅延を報告。継続運用は別gate。

## 概算・対象外

新しい専用合成往復の東京7日保守見積（無料枠なし、5000 API/Lambda、S3込み）約USD0.074、任意alarm込みUSD0.174。同回数全部15秒timeoutでも約USD0.182（alarm別）。旧広い見積$0.26/$0.36は上積みの比較目安。単発一往復は少量だが、IdP・Webhook秘密保管・Grok/ChatGPT・税等は別、現行料金も作成前に再照合。予算警告$0.50、運用目安$2は既存提案で本人確認前、費用上限の強制ではない。期間/保持と手動消去の条件を確定してから開始。

MCP Events/subscribe、自動起床・定時収集、実SNS/新聞、既存SSP Relay移行、PC/ngrok公開、恒久的な応答自動化、VPC/NAT/EC2/追加CMK・外部一般公開・他会話/データへのアクセスは第1フェーズ外。AWS資源に変更を加えるまで既存C候補は停止し、M81全体の完了とは別とする。

オフライン最終検証39/39、東京cfn-lint 1.64.0 exit0、固定SDK同梱ZIP反復一致（[検証記録](../../experiments/m81-partner-pilot/verification.json)）。実AWS管理権限・正式OAuth/JWT/両クライアント接続・Grok書込承認・実Webhook/本番データはまだ未実証。次は本人の管理用ID/MFA・予算/期限・OAuth条件の確定と作成gateであり、これ以上の機能追加を先行させない。

## 追補：専用権限・命名・既存API ID固定（2026-12-30 JST）

本人指示：実AWSリソース/ポリシー/role名にマイルストーン名を入れない。開発管理のみM81、実名前は `assistant-bridge`。汎用admin作成・MFA登録/ログイン済み（本人報告）、既存adminは維持。本人条件は月平均$1/日、7日$2運用目安（硬上限なし）。Lambda unreserved concurrency=102以上が必要で、本人実測回答待ち。root MFA登録確認、Cognito Essentialsまたは既存IdPの正式選択、作成の明示承認は前提として残る。費用・資格・認証は未実施。

旧API本体をCFNで新規作成する案は取り消し、root一度の閉鎖bootstrapでexact API IDを取得する（disable execute-api endpoint、stage/route/integration/authorizer無し）。V2の子タグ継承を仮定せず、そのID下に限定したCFN service roleと版固定S3 template/ZIP、別々の期限付きruntime permissions boundary、adminの期限/MFA/対象限定managed pilot grantsによって委譲。CFNにrole作成/inline設定を許すのは対応するroot固定boundary必須、boundary/CFN roleへの任意更新・ユーザー自己権限操作は不可。CFNにはAPI子のみ、初期closed→metadata→JWT ingress→dispatch→closedを独立gate。通常の終了はadminで行い、自分のexact pilot grantsのみ最後にdetach、不要なroot再ログインを減らす。作成途中不明は自動再試行なし、閉鎖維持と残存確認。

本人用の具体手順・公式資料：[bootstrap手渡し](../../experiments/m81-partner-pilot/BOOTSTRAP-HANDOFF.md)。OAuth優先候補Cognito Essentials（managed login resource binding / code+PKCE、2主体/role別URL/scope、自己登録・公開DCR・M2M無し）。既存OAuth利用も可、Grok含む実クライアント対応と公式書込承認は別gate。合成fixtureでポリシーと全owner workflow（fake AWS only）を検証。IAM Access Analyzer実検査やactual CloudShell MFAはこれからであり、実現場のdependent actionsを満たすと断定しない。実AWS/課金/鍵/外部POST未実施。
