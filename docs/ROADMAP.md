# ロードマップ

ここは承認済みマイルストーンの ID・目的・優先度・依存関係の正本（main 掲載版）である。登録・統合時点の状態は [PROGRESS](PROGRESS.md)、個別の最新作業記録の参照方法は [開発運用手順](operations/development-workflow.md) を参照する。

## 現在の定義

| ID | 名称 | 優先度・着手条件 | 依存 ID | 作業ブランチ（未着手は予定名） | 詳細 |
| --- | --- | --- | --- | --- | --- |
| MGMT-01 | 進捗管理手法の策定 | 管理基盤 | なし | `milestone/MGMT-01-progress-management` | [MGMT-01](milestones/MGMT-01.md) |
| MGMT-02 | main 統合規則の改定・アプリマイルストーン登録 | 管理基盤 | MGMT-01 | `milestone/MGMT-02-merge-policy-and-roadmap` | [MGMT-02](milestones/MGMT-02.md) |
| M03 | 羽衣ちゃんの表示・ウィンドウの見た目の調整 | 最高 | 未確定（下記参照） | `milestone/M03-character-and-window-ui` | [M03](milestones/M03.md) |
| M04 | Dotからの能動的な発言 | 高 | 未確定（下記参照） | `milestone/M04-dot-proactive-messages` | [M04](milestones/M04.md) |
| M05 | 他会話とのスレッド統合・履歴同期 | 高 | M03・M04（完了）、M08の実行基盤 | `milestone/M05-other-conversations` | [M05](milestones/M05.md) |
| M06 | 通信状態の管理・障害復旧と購読窓の表示 | 中 | M03 の基本 UI（完了）、詳細依存は設計時に確認 | `milestone/M06-connection-status` | [M06](milestones/M06.md) |
| MGMT-07 | デスクトップ追加機能のマイルストーン登録 | 管理基盤 | MGMT-02 | `milestone/MGMT-07-register-desktop-behaviors` | [MGMT-07](milestones/MGMT-07.md) |
| M08 | 起動・終了管理とスタートアップによる自動起動 | 高 | M03 の基本 UI を先行（詳細依存は未確定） | `milestone/M08-startup` | [M08](milestones/M08.md) |
| M09 | メッセージ・マウスイベントに応じた羽衣ちゃんのアクション | 中（早期並行着手候補） | M03（表示・操作） | `milestone/M09-character-reactions` | [M09](milestones/M09.md) |
| M10 | 時間経過に応じたデスクトップ上のランダム移動 | 低 | M03（位置制御）、M09 は未確定 | `milestone/M10-autonomous-desktop-movement` | [M10](milestones/M10.md) |
| MGMT-11 | M08 の起動管理範囲・優先度改定 | 管理基盤 | MGMT-07 | `milestone/MGMT-11-expand-startup-scope` | [MGMT-11](milestones/MGMT-11.md) |
| MGMT-12 | M06 の通信管理・障害復旧範囲と優先度改定 | 管理基盤 | MGMT-11 | `milestone/MGMT-12-expand-communication-recovery` | [MGMT-12](milestones/MGMT-12.md) |
| MGMT-13 | 新着解除改善マイルストーンの登録 | 管理基盤 | MGMT-12 | `milestone/MGMT-13-register-new-message-clearing` | [MGMT-13](milestones/MGMT-13.md) |
| M14 | 履歴閲覧操作に応じた新着解除 | 低 | M03（会話・履歴UI、完了）。M06との整合は設計時に確認 | `milestone/M14-new-message-clearing` | [M14](milestones/M14.md) |
| MGMT-15 | M04・M06の優先度改定とM09の早期並行着手方針 | 管理基盤 | MGMT-13、M08 | `milestone/MGMT-15-reprioritize-proactive-and-reactions` | [MGMT-15](milestones/MGMT-15.md) |
| MGMT-16 | M06への購読元接続不一致・ツール更新後の復旧課題の追記 | 管理基盤 | MGMT-15 | `milestone/MGMT-16-record-subscription-connection-mismatch` | [MGMT-16](milestones/MGMT-16.md) |
| MGMT-17 | 他会話アクセスの3分割・クラウド対象限定 | 管理基盤 | MGMT-16、M04 | `milestone/MGMT-17-split-cloud-conversation-access` | [MGMT-17](milestones/MGMT-17.md) |
| M18 | 複数会話スレッド切替（M05・M19へ分離統合） | 独立開発なし | M05（閲覧・選択）、M19（入力） | 独立枝なし | [M18](milestones/M18.md) |
| M19 | 他会話への発言送信・入力境界 | 高 | M05 | `milestone/M19-cloud-conversation-send` | [M19](milestones/M19.md) |
| MGMT-20 | M18へ起動時の入力窓の改善を記録 | 管理 | M18の登録 | `milestone/MGMT-20-record-startup-input` | [MGMT-20](milestones/MGMT-20.md) |
| M21 | キャラクターアクションの順番・中断制御と終了演出 | 優先度は着手時に確認 | M09、終了経路はM08 | `milestone/M21-action-sequencing` | [M21](milestones/M21.md) |
| M22 | 会話吹き出しの本文枠の位置合わせ・長文表示 | 優先度は着手時に確認 | M03 | `milestone/M22-bubble-body-alignment` | [M22](milestones/M22.md) |
| MGMT-23 | M05の作業分離とSSP追加要望の登録 | 管理 | MGMT-20、M05・M03・M08・M09の定義 | `milestone/MGMT-23-register-ssp-followups` | [MGMT-23](milestones/MGMT-23.md) |
| MGMT-24 | M22に長文最終行のはみ出し修正を記録 | 管理 | M22の登録 | `milestone/MGMT-24-record-bubble-overflow` | [MGMT-24](milestones/MGMT-24.md) |

| MGMT-25 | 履歴表示・背景透過・画像送受信の追加要望を登録 | 管理 | MGMT-24、M14・M22の定義 | `milestone/MGMT-25-register-history-timeout-and-window-opacity` | [MGMT-25](milestones/MGMT-25.md) |
| M26 | 新着でない履歴カードの時間経過による非表示 | 優先度は着手時に確認 | M03、M14の新着判定と整合 | `milestone/M26-history-card-timeout` | [M26](milestones/M26.md) |
| M27 | 会話履歴窓・入力窓の背景透過 | 優先度は着手時に確認 | M03、M22の表示と整合 | `milestone/M27-conversation-window-opacity` | [M27](milestones/M27.md) |

| M28 | 会話履歴のMarkdown表示 | 優先度は着手時に確認 | M03、M22の改ページと整合 | `milestone/M28-history-markdown` | [M28](milestones/M28.md) |
| M29 | 添付ファイルの送受信と画像プレビュー | 優先度は着手時に確認 | M03、M04の送受信。追加連携は設計時に確認 | `milestone/M29-image-attachments` | [M29](milestones/M29.md) |

| MGMT-30 | 継続指示の記録・再確認と動作確認の依頼ルール | 管理 | MGMT-25 | `milestone/MGMT-30-record-standing-verification-rules` | [MGMT-30](milestones/MGMT-30.md) |
| MGMT-31 | 購読窓の表示調整と履歴ブックマークの登録 | 管理 | MGMT-30、M06 | `milestone/MGMT-31-register-status-and-bookmarks` | [MGMT-31](milestones/MGMT-31.md) |
| M32 | 会話履歴のブックマークと呼び出し（読書中の保護を含む） | 優先度は着手時に確認 | M03・M14・M26・M47・M58・M89。外部会話はM05確定版と整合 | `milestone/M32-history-bookmarks` | [M32](milestones/M32.md) |
| M33 | 状況判断・キャラクターアクション選定ロジックの刷新 | 低（余力時、素材と独立に再開） | M21（再生・中断）、M128（定義分離）を利用。M10は移動候補のみ、M108は確認済み作業状態のみ。M132の作画を待たない | `milestone/M33-contextual-action-selection` | [M33](milestones/M33.md) |
| MGMT-34 | M21の範囲変更と状況に応じた動作選択の登録 | 管理 | M21、MGMT-31 | `milestone/MGMT-34-split-action-selection` | [MGMT-34](milestones/MGMT-34.md) |
| M35 | 長文の会話窓の高さ調整と全文表示 | 優先度は着手時に確認 | M03・M22（既存UI・左右位置） | `milestone/M35-bubble-text-fit` | [M35](milestones/M35.md) |
| MGMT-36 | 長文の会話窓の再発対応を登録 | 管理 | M22、MGMT-34 | `milestone/MGMT-36-register-bubble-text-fit` | [MGMT-36](milestones/MGMT-36.md) |
| M37 | 羽衣ちゃんのイラストの髪の隙間の透過修正 | 優先度は着手時に確認 | M03の立ち絵、M09のアクション素材 | `milestone/M37-hair-gap-alpha` | [M37](milestones/M37.md) |
| MGMT-38 | イラストの透過修正を登録 | 管理 | MGMT-36 | `milestone/MGMT-38-register-hair-gap-alpha` | [MGMT-38](milestones/MGMT-38.md) |
| MGMT-39 | キャラクター動作の拡張方針を恒久化 | 管理 | M21、MGMT-30 | `milestone/MGMT-39-action-extensibility-rule` | [MGMT-39](milestones/MGMT-39.md) |
| MGMT-40 | キャラクターアクションの追加計画と運用を登録 | 管理 | MGMT-39、M33 | `milestone/MGMT-40-register-character-action-followups` | [MGMT-40](milestones/MGMT-40.md) |
| M41 | アプリ起動とキャラクター操作時のアクション | 優先度は着手時に確認 | M03・M08・M09・M21（完了）、M53共通再生（実装・統合）、M47と操作境界を確認 | `milestone/M41-startup-reaction` | [M41](milestones/M41.md) |
| MGMT-42 | 履歴発言の折りたたみを登録 | 管理 | MGMT-40 | `milestone/MGMT-42-register-history-collapse` | [MGMT-42](milestones/MGMT-42.md) |
| M43 | 履歴の発言ごとの折りたたみ表示 | 優先度は着手時に確認 | M03・M22、M35と整合 | `milestone/M43-history-message-collapse` | [M43](milestones/M43.md) |
| MGMT-44 | 共通テスト基盤の計画を登録 | 管理 | MGMT-42 | `milestone/MGMT-44-register-shared-test-runner` | [MGMT-44](milestones/MGMT-44.md) |
| M45 | 自動テストの共通実行基盤 | 最優先 | MGMT-44 | `milestone/M45-shared-test-runner` | [M45](milestones/M45.md) |
| MGMT-46 | 履歴・入力窓の操作改善とキャラクターアクションの追加を登録 | 管理 | MGMT-44、M41の定義 | `milestone/MGMT-46-register-conversation-interaction` | [MGMT-46](milestones/MGMT-46.md) |
| M47 | 履歴の未読アイコン配置と新着からの返信導線 | 優先度は着手時に確認 | M03・M14（完了）、M18との整合を確認 | `milestone/M47-unread-and-reply-controls` | [M47](milestones/M47.md) |
| MGMT-48 | 頭上窓の新着選択時の履歴配置をM47へ追加 | 管理 | MGMT-46、M47・M14の定義 | `milestone/MGMT-48-record-unread-history-layout` | [MGMT-48](milestones/MGMT-48.md) |
| MGMT-49 | 待機時の瞬き・回答待ちモーションの速度調整をM33に追加 | 管理 | MGMT-48、M21・M33 | `milestone/MGMT-49-record-idle-motion-pacing` | [MGMT-49](milestones/MGMT-49.md) |
| MGMT-50 | 履歴カード優先のスクロールをM47に追加 | 管理 | M47、M35・M28 | `milestone/MGMT-50-record-history-scroll-priority` | [MGMT-50](milestones/MGMT-50.md) |
| MGMT-51 | main統合時の未完了一覧の報告を定例化 | 管理 | MGMT-50、開発運用手順 | `milestone/MGMT-51-record-completion-backlog` | [MGMT-51](milestones/MGMT-51.md) |
| MGMT-52 | 手振りの途切れをM53として登録 | 管理 | MGMT-51、M21 | `milestone/MGMT-52-register-finite-motion-continuity` | [MGMT-52](milestones/MGMT-52.md) |
| M53 | 有限モーションが短い押下で途切れる不具合を修正 | 優先度は着手時に確認 | M21（完了）、M41と共通再生の境界を確認 | `milestone/M53-finite-motion-continuity` | [M53](milestones/M53.md) |
| MGMT-54 | 共通制御とデータ定義の開発原則を明記 | 管理 | M21・M41・M53 | `milestone/MGMT-54-record-data-driven-design` | [MGMT-54](milestones/MGMT-54.md) |
| MGMT-55 | 開閉アイコンの現在状態表示を登録 | 管理 | M08・M43 | `milestone/MGMT-55-register-disclosure-state` | [MGMT-55](milestones/MGMT-55.md) |
| M56 | 開閉アイコンで現在の展開状態を表示 | UI改善 | M08・M43（完了） | `milestone/M56-disclosure-state` | [M56](milestones/M56.md) |
| MGMT-57 | 発言単位のスレッド機能を登録 | 管理 | M47・M18・M19との境界確認 | `milestone/MGMT-57-register-message-threads` | [MGMT-57](milestones/MGMT-57.md) |
| M58 | スレッド機能の実装（発言ごとの返信） | 着手時に確認 | M03・M14。M47・M18・M19と操作境界を確認 | `milestone/M58-message-threads` | [M58](milestones/M58.md) |
| MGMT-59 | 製品仕様と作業記録の分離 | 管理 | 文書と参照先の照合 | `milestone/MGMT-59-product-specifications` | [MGMT-59](milestones/MGMT-59.md) |
| M60 | 起動設定プロファイル | 着手承認済み | M08 | `milestone/M60-startup-profiles` | [M60](milestones/M60.md) |
| MGMT-61 | 起動設定プロファイルの登録 | 管理 | 採番・登録照合 | `milestone/MGMT-61-register-startup-profiles` | [MGMT-61](milestones/MGMT-61.md) |
| M62 | 履歴カードのスレッドタイトルのクリック範囲修正 | 着手承認済み | M58（完了） | `milestone/M62-thread-title-hit-target` | [M62](milestones/M62.md) |
| MGMT-63 | スレッドタイトルのクリック範囲修正の登録 | 管理 | M58の完了と採番の照合 | `milestone/MGMT-63-register-thread-title-hit-target` | [MGMT-63](milestones/MGMT-63.md) |
| M64 | スレッド一覧の返信先と単独発言表示 | 着手承認済み | M58・M62・M26（完了） | `milestone/M64-clear-empty-reply-on-thread-list` | [M64](milestones/M64.md) |
| MGMT-65 | スレッド一覧の操作改善の登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-65-register-empty-reply-reset` | [MGMT-65](milestones/MGMT-65.md) |
| M66 | メッセージ文字数制限の撤廃または明示 | 優先度未定 | 既存の入力・中継経路 | `milestone/M66-message-length-policy` | [M66](milestones/M66.md) |
| MGMT-67 | メッセージ文字数制限見直しの登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-67-register-message-length-policy` | [MGMT-67](milestones/MGMT-67.md) |
| M71 | クリップボードからの添付 | 着手承認済み | M29 | `milestone/M71-clipboard-attachments` | [M71](milestones/M71.md) |
| MGMT-72 | クリップボードからの添付の登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-72-register-clipboard-attachments` | [MGMT-72](milestones/MGMT-72.md) |
| M73 | 羽衣ちゃんの発言の扱いを統一 | 設計着手承認済み | M04・M58・M29 | `milestone/M73-assistant-message-parity` | [M73](milestones/M73.md) |
| MGMT-74 | 羽衣ちゃんの発言の扱いの統一を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-74-register-assistant-message-parity` | [MGMT-74](milestones/MGMT-74.md) |
| M75 | 話しかけ窓の時間経過による透過・非表示 | 設計着手承認済み | M03・M26（完了） | `milestone/M75-composer-idle-visibility` | [M75](milestones/M75.md) |
| MGMT-76 | 話しかけ窓の自動非表示を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-76-register-composer-idle-visibility` | [MGMT-76](milestones/MGMT-76.md) |
| M77 | 履歴の下端カードの表示領域を優先 | 着手承認済み | M22・M75（完了） | `milestone/M77-history-bottom-fit` | [M77](milestones/M77.md) |
| MGMT-78 | 履歴の下端優先表示を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-78-register-history-bottom-fit` | [MGMT-78](milestones/MGMT-78.md) |
| M79 | 各画面の表示計画と描画の分離 | 設計着手承認済み | M77（先行実装・確認） | `milestone/M79-ui-render-planning` | [M79](milestones/M79.md) |
| MGMT-80 | 表示計画と描画の分離を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-80-register-ui-render-planning` | [MGMT-80](milestones/MGMT-80.md) |
| M81 | X・SNSの公開情報収集 | 設計着手承認済み | M04（既存の会話・通知経路） | `milestone/M81-social-information-search` | [M81](milestones/M81.md) |
| MGMT-82 | X・SNSの公開情報収集を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-82-register-social-information-search` | [MGMT-82](milestones/MGMT-82.md) |
| M83 | 長い履歴の上スクロールと単発スレッドへの導線 | 優先度は着手時に確認 | M47・M58・M62・M77（統合済み）。M79と設計整合、実装依存なし | `milestone/M83-history-scroll-layout` | [M83](milestones/M83.md) |
| MGMT-84 | 履歴表示崩れと単発スレッド導線を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-84-register-history-scroll-layout` | [MGMT-84](milestones/MGMT-84.md) |
| MGMT-85 | バグ修正の原因確定を本番反映の条件にする | 管理 | MGMT-84 | `milestone/MGMT-85-record-root-cause-gate` | [MGMT-85](milestones/MGMT-85.md) |
| M86 | スレッド操作とMCPの返信・自発発話を独立させる | 優先度は着手時に確認 | M58・M73（統合済み）。M83とは独立 | `milestone/M86-pending-message-thread-move` | [M86](milestones/M86.md) |
| MGMT-87 | 返信待ち発言の移動制限の修正を登録 | 管理 | 採番・対象範囲の照合 | `milestone/MGMT-87-register-pending-message-thread-move` | [MGMT-87](milestones/MGMT-87.md) |
| MGMT-88 | M86の対象をスレッド操作全体に明確化 | 管理 | M86・MGMT-87 | `milestone/MGMT-88-clarify-thread-operation-independence` | [MGMT-88](milestones/MGMT-88.md) |
| M89 | 履歴の待機時間を実操作でのみ更新する | 優先度は着手時に確認 | M26・M75（統合済み）。M83とは独立 | `milestone/M89-history-idle-input` | [M89](milestones/M89.md) |
| MGMT-90 | 履歴の待機時間と操作判定の見直しを登録 | 管理 | M26・M75の仕様と採番を照合 | `milestone/MGMT-90-register-history-idle-input` | [MGMT-90](milestones/MGMT-90.md) |
| MGMT-91 | 自動テストの例外ログ共通化 | 管理（M83とは独立） | M45・MGMT-69 | `milestone/MGMT-91-shared-test-exception-logging` | [MGMT-91](milestones/MGMT-91.md) |
| MGMT-92 | 例外ログ共通化の登録・確認手順の記録 | 管理 | MGMT-91の範囲・採番照合 | `milestone/MGMT-92-register-test-exception-logging` | [MGMT-92](milestones/MGMT-92.md) |
| M93 | 自動で開いたスレッドと返信先を揃える | 着手時に確認 | M58（統合済み）。M89・M86とは独立 | `milestone/M93-thread-composer-destination` | [M93](milestones/M93.md) |
| MGMT-94 | M93の登録 | 管理 | M93の採番・範囲照合 | `milestone/MGMT-94-register-thread-composer-destination` | [MGMT-94](milestones/MGMT-94.md) |
| M95 | 履歴のMarkdownリンクを有効化 | 着手時に確認 | M28・M83（統合済み） | `milestone/M95-history-markdown-links` | [M95](milestones/M95.md) |
| MGMT-96 | M95の登録 | 管理 | M95の採番・範囲照合 | `milestone/MGMT-96-register-history-markdown-links` | [MGMT-96](milestones/MGMT-96.md) |
| M97 | 仮想デスクトップのアプリ単位固定 | 着手済み（限定修正） | M03・M08（統合済み） | `milestone/M97-virtual-desktop-app-pinning` | [M97](milestones/M97.md) |
| MGMT-98 | M97の登録 | 管理 | M97の採番・範囲照合 | `milestone/MGMT-98-register-virtual-desktop-app-pinning` | [MGMT-98](milestones/MGMT-98.md) |
| MGMT-99 | 調査段階からのマイルストーン登録 | 管理 | 開発運用手順 | `milestone/MGMT-99-register-investigations-before-start` | [MGMT-99](milestones/MGMT-99.md) |
| MGMT-100 | 要件定義から始める開発手順を明文化 | 管理 | MGMT-99、開発運用手順 | `milestone/MGMT-100-development-phase-order` | [MGMT-100](milestones/MGMT-100.md) |
| M101 | SSP のデスクトップショートカット操作 | 優先度は着手時に確認 | M47・M58・M62・M75・M83・M89・M93の既存操作と整合 | `milestone/M101-desktop-shortcuts` | [M101](milestones/M101.md) |
| MGMT-102 | M101・M103 の登録 | 管理 | MGMT-99・MGMT-100、既存マイルストーン照合 | `milestone/MGMT-102-register-desktop-shortcuts` | [MGMT-102](milestones/MGMT-102.md) |
| M103 | プラグイン承認待ち中の SSP 応答継続 | 優先度は着手時に確認 | M04・M06・M73の既存経路と整合、公式承認インターフェースに従う | `milestone/M103-approval-wait-responsiveness` | [M103](milestones/M103.md) |
| M104 | スクロールジェスチャの操作先維持 | 先行着手承認済み | M101・M47・M83・M26・M89。M79と設計整合、M05と回帰 | `milestone/M104-scroll-gesture-ownership` | [M104](milestones/M104.md) |
| M105 | スレッド一覧の最終発言時刻 | 優先度は着手時に確認 | M58・M62。通常SSPはM05と独立、外部時刻はM05契約に整合 | `milestone/M105-thread-last-message-time` | [M105](milestones/M105.md) |
| MGMT-106 | 履歴利用性の要件登録 | 管理 | M32・M104・M105、既存マイルストーン照合 | `milestone/MGMT-106-register-history-usability` | [MGMT-106](milestones/MGMT-106.md) |
| MGMT-107 | 履歴利用性の要件補正とM104着手記録 | 管理 | MGMT-106、M32・M104・M105 | `milestone/MGMT-107-refine-history-usability` | [MGMT-107](milestones/MGMT-107.md) |
| M108 | 作業状態に応じたイラストアクション（調査・作成） | 優先度は着手時に確認 | M09・M21・M53の共通再生、M33の選択設計、M05状態・M103待機境界と整合 | `milestone/M108-work-activity-motions` | [M108](milestones/M108.md) |
| MGMT-109 | 作業中アクションの要件と初期設計案の登録 | 管理 | M108・M33、既存アクション体系の照合 | `milestone/MGMT-109-register-work-activity-motions` | [MGMT-109](milestones/MGMT-109.md) |
| M110 | 履歴の折り畳み状態とカード復帰の回帰 | 着手時に確認 | M28・M83・M95・M104（統合済み）、MGMT-91診断契約 | `milestone/M110-history-collapse-restoration` | [M110](milestones/M110.md) |
| MGMT-111 | 共通例外ログ統合後のWindows実機回帰 | 管理 | MGMT-91の統合、全体合格判定はM33・M110の関連残件解消後 | `milestone/MGMT-111-post-merge-windows-regression` | [MGMT-111](milestones/MGMT-111.md) |
| MGMT-112 | 共通検査で判明した残件の登録・分離 | 管理 | MGMT-91、M33・M110・MGMT-111の範囲と採番照合 | `milestone/MGMT-112-register-regression-followups` | [MGMT-112](milestones/MGMT-112.md) |
| M113 | 一覧カードからスレッド詳細を開く操作の統一 | 本人変更依頼・着手 | M32・M58・M62・M93・M105、M05外部認可・M95/M104回帰 | `milestone/M113-thread-card-activation` | [M113](milestones/M113.md) |
| MGMT-114 | M113の登録 | 管理 | 既存M32/M62/M105範囲・採番照合 | `milestone/MGMT-114-register-thread-card-activation` | [MGMT-114](milestones/MGMT-114.md) |
| M115 | 履歴カード右上アイコンの表示順修正 | 優先度は着手時に確認 | M28・M47・M32（統合済み）、M79・M113との回帰 | `milestone/M115-history-card-icon-order` | [M115](milestones/M115.md) |
| MGMT-116 | M115の登録 | 管理 | M28・M47・M32の規定と既存採番照合 | `milestone/MGMT-116-register-card-icon-order` | [MGMT-116](milestones/MGMT-116.md) |
| M117 | 履歴スクロールと窓切替の分離・スクロールバー表示 | 優先度は着手時に確認 | M101・M104・M47・M83・M89・M79、M05外部履歴・M113との回帰 | `milestone/M117-history-scroll-boundary-and-overlay` | [M117](milestones/M117.md) |
| MGMT-118 | M117の登録 | 管理 | M101・M104と履歴表示規定・採番照合 | `milestone/MGMT-118-register-history-scroll-usability` | [MGMT-118](milestones/MGMT-118.md) |
| MGMT-119 | M117の履歴窓全体スクロールバー範囲の明確化 | 管理 | M117、M47・M79・M05既存履歴 | `milestone/MGMT-119-clarify-history-scrollbar-scope` | [MGMT-119](milestones/MGMT-119.md) |
| M120 | 指定発言から開いた履歴の下スクロール誤閉鎖修正 | 高（利用者報告、優先度高め） | M32・M47・M58・M101・M104・M113・M117、M79表示計画・M05外部履歴の回帰 | `milestone/M120-anchored-history-scroll` | [M120](milestones/M120.md) |
| MGMT-121 | M120の登録 | 管理 | M113・M117の範囲・採番照合 | `milestone/MGMT-121-register-anchored-history-scroll` | [MGMT-121](milestones/MGMT-121.md) |
| M122 | ブックマーク一覧からの履歴遷移統一 | 高（利用者報告） | M32・M113・M117・M120 | `milestone/M122-bookmark-history-navigation` | [M122](milestones/M122.md) |
| MGMT-123 | M122の登録 | 管理 | M120・採番照合 | `milestone/MGMT-123-register-bookmark-history-navigation` | [MGMT-123](milestones/MGMT-123.md) |
| M124 | 会話窓を開く際の顔を乗り出すモーションの改作 | 優先度は着手時に確認（利用者追加希望） | M41・M21・M53の既存左右演出と遷移安全性 | `milestone/M124-conversation-open-curiosity` | [M124](milestones/M124.md) |
| MGMT-125 | M124の登録 | 管理 | M41・採番照合 | `milestone/MGMT-125-register-conversation-open-curiosity` | [MGMT-125](milestones/MGMT-125.md) |
| M126 | 既存モーションの作画・再生連続性改善 | 中高（起動時お辞儀は優先、他は段階） | M09・M21・M41・M53の既存演出、M33通常待機の回帰。M108・M124候補は各担当で別途管理 | `milestone/M126-motion-continuity` | [M126](milestones/M126.md) |
| MGMT-127 | M126の調査結果・改善範囲登録 | 管理 | 採番・既存演出との範囲照合 | `milestone/MGMT-127-register-motion-continuity` | [MGMT-127](milestones/MGMT-127.md) |
| M128 | モーションデータと起動タイミング定義の分離 | 高（M126の作画修正と競合しない段階で実装） | M21・M41・M53の既存再生/発動規則、M126共通bowの先行例、M108・M124の既存候補 | `milestone/M128-motion-data-trigger-separation` | [M128](milestones/M128.md) |
| MGMT-129 | M128の登録・全体設計文書の整備 | 管理 | 採番・M126との範囲照合 | `milestone/MGMT-129-register-motion-data-trigger-separation` | [MGMT-129](milestones/MGMT-129.md) |
| MGMT-130 | モーションの作画・速度評価基準の補正 | 管理 | M126の実機所見・M128のデータ分離設計 | `milestone/MGMT-130-motion-authoring-criteria` | [MGMT-130](milestones/MGMT-130.md) |
| MGMT-131 | Windows実機確認コマンドの案内形式統一 | 管理 | M128実機確認、既存AGENTSの確認依頼規約 | `milestone/MGMT-131-windows-confirmation-command-format` | [MGMT-131](milestones/MGMT-131.md) |
| M132 | 混乱モーションの作画・再生受入 | 保留（既存の本人保留を継承） | M21・M53・M128の再生・定義、M33の適格候補／安全境界。M33の選定検証は待たせない | `milestone/M132-confusion-motion-artwork` | [M132](milestones/M132.md) |
| MGMT-133 | M33の選定ロジックと素材工程の分離 | 管理 | M33・M108・M10・M128・M132の範囲照合 | `milestone/MGMT-133-separate-motion-selection-and-artwork` | [MGMT-133](milestones/MGMT-133.md) |
| MGMT-134 | PowerShell管理上の改行コード正規化 | 管理 | .gitattributes、M33確認枝の改行差分復旧、MGMT-131 | `milestone/MGMT-134-powershell-line-ending-normalization` | [MGMT-134](milestones/MGMT-134.md) |
| MGMT-135 | テスト例外の重大度別サマリ・詳細ログ | 管理 | MGMT-91、MGMT-69、MGMT-131 | `milestone/MGMT-135-test-exception-detail` | [MGMT-135](milestones/MGMT-135.md) |
| MGMT-68 | 自動検査ログの出力レベル選択 | 管理 | M45の共通実行入口 | `milestone/MGMT-68-test-log-level` | [MGMT-68](milestones/MGMT-68.md) |
| MGMT-69 | 自動検査ログの標準レベル化 | 管理 | MGMT-68の出力設定 | `milestone/MGMT-69-standard-test-log-level` | [MGMT-69](milestones/MGMT-69.md) |
| MGMT-70 | 自動検査のREADME実行例を統一 | 管理 | MGMT-69のログ選択 | `milestone/MGMT-70-readme-test-output` | [MGMT-70](milestones/MGMT-70.md) |

## 着手順と依存

- M03 はアプリの必須機能であり、最優先で基本 UI を実用段階に進める。M04～M06・M08～M10 は原則その後に検討する。M03 の完了自体を一律の技術的依存とはせず、完了前の並行着手は必要性を整理しユーザーと合意する。
- MGMT-15時点の経緯: M03（最高）・M08（高）はユーザー受入に基づき完了。M04は高、M05・M06・M09は中、M10・M14は低とした（現行のM05・M18・M19の優先度は後述のMGMT-17を参照）。M08の初期化通知補完・stdioパス修正後に会話往復の成功を確認しており、M06の緊急性は下がった。次はM04を優先し、M09も早期に並行着手できる候補とする。M09の優先度は中のまま維持する。M04とM09に相互の完了を一律の着手条件とする技術依存は設定しない。各自の専用枝・担当・検証を分離し、共通のメッセージ受信イベント境界を設計時に合意する。M04を先に統合することを第一候補とし、後から統合する枝は最新mainを取り込み、結合回帰を確認する。実装・並行着手は別途指示を受けて開始する。M09はM03の表示・操作、M10はM03の位置制御を基礎とする。M09とM10の技術依存の詳細は着手時に確認する。
- 2026-11-25 のユーザー指示により、起動時の全体ビルドと稼働中 DLL のロック、トンネル配下のプロセス再生成に関する運用改善を M08 に集約し、優先度を中から高に変更した。M03 の追加実装課題にはしない。
- 2026-11-25 のユーザー指示により、M06 を通信状態の可視化に加え、購読の管理、診断、配信済み未回答の扱い、安全な障害復旧を含む範囲に拡張し、優先度を低から高へ変更した。M03 のデザイン調整は完了として区切る。
- 2026-11-25 の追加指示（MGMT-15）により、M06を高から中、M04を中から高へ変更する。M06の範囲は縮小しない。M09は中を維持し、M04と早期に並行着手する候補とする。
- 2026-11-26 の追加指示（MGMT-16）により、M04で受領したツール更新後の購読元接続不一致をM06の障害例・追加完了条件として記録する。M06の中優先度・未着手は維持する。
- M14 は履歴のアクティブ化・スクロール操作による新着解除を扱う。M06 の通信状態の区別・障害復旧とは分離し、低優先度とする。M03 の完了は維持する。
- 2026-11-26 のユーザー承認（MGMT-17）により、M05を高優先度の他会話の回答受信・会話管理基盤へ改定し、M18（複数会話スレッドの切り替えUI）、M19（他会話への発言送信）を高優先度で登録する。当面の外部会話対象はクラウドChat／クラウドWorkのみ。ローカルWorkは対象外。M05の初期工程で受信・将来の送信先識別の実現可能性を種別ごとに調査し、対応不能な範囲はユーザーとの合意を経て変更する。M05 → M18 → M19の順に基盤と実装・統合を進める。M09は既存担当で継続し、M05の調査と並行できるが共有箇所の実装は調整する。M06・M09は中、M10・M14は低のまま維持する。今回の3分割は定義・登録のみであり、アプリ実装の着手・新たな会話の作成は別途行う。
- MGMT-23: M05のクラウドWork取得と通常Chat本文調査を別作業として追跡する。Workのひな型を先行し、Chat調査は余力があるときに並行する。操作はSSP内で完結し、M05全体の完了条件は縮小しない。M21はM09、M22はM03と関連するが、いずれも完了済み範囲の履歴を開き直さない後続項目とする。M21の終了演出はM08の正常終了経路と協調する。
- MGMT-25: 履歴カードの時間経過による非表示は M26、履歴窓・入力窓の背景透過は M27。M14 は閲覧操作による新着解除のまま、M22 は位置合わせ・長文表示のまま。Markdown表示は M28、画像ファイル送受信は M29。共有する表示箇所は統合時に回帰を確認する。
- アプリ本体マイルストーンの名称・目的・優先度はユーザーの提示・承認に基づく。詳細な仕様・完了条件は着手時に確定する。個別記録の完了条件は暫定案であり、未承認の仕様追加を意味しない。
- 既存の通信実証は現行実装の成果として扱い、新たなアプリ本体マイルストーンにはしない。
- M45 を最優先とし、現行ソースの自動テストを共通の入口へまとめる。画面機能の修正や他のマイルストーンの完了条件を置き換えない。

- MGMT-46: 起動およびキャラクター操作時の演出を M41 にまとめ、履歴の未読アイコン配置と新着から返信する操作を M47 に登録する。アプリの終了と窓を閉じる操作は分ける。M14の新着解除やM21の終了制御の仕様は変更しない。

- MGMT-48: 頭上窓の「新着」を明示選択した場合の履歴配置をM47に追加する。最古の新着を表示し、その範囲で新しい新着を優先し、最後に選択前の表示との差を抑える。返信導線は最下部の操作窓の「話しかける」アイコンとし、自動受信とM14の既読判定は変更しない。

- MGMT-49: 通常待機の瞬きと回答待ちモーションをゆったりさせる調整をM33に追加する。状況別の選択方式、Work連携や自律移動を待たず、既存のローカル動作の調整として検討できる。

- MGMT-133: M33の本来の選定ロジックと新規作画の受入を分離。混乱素材の残工程をM132へ移管し、既存の自動演技保留を継承する。M33は既存素材・見送り・合成候補で選定の検証を先行し、ローカルモデル比較も独立して進める。移動候補だけM10、実作業通知・作業演技はM108の責務とする。選定の安全境界は維持し、未承認素材の発火・統合はしない。M128の統合済み定義分離を土台とし、機能名・共通検査の責務分割はしない。

## 更新方針

- 管理系 ID は `MGMT-01` 形式、アプリ本体は `M03` 形式とする。接頭辞にかかわらず数字部分は全マイルストーンで共通の連番とする。登録済みの番号は完了・保留・中止等の状態にかかわらず永久に再利用しない。欠番は詰めない。
- 新規採番は管理窓口で直列化する。main の一覧・個別記録、登録履歴、予約済みの ID、作業枝の一覧を確認し、確保済みの最大番号に1を加えた番号を確保する。最低2桁とし、100以降は3桁以上を用いる。登録・予約済み ID は変更しない。未登録の暫定案は正式登録前に変更できる。名称変更や範囲変更は個別記録に履歴を残す。
- 完了・中止等の ID も一覧に残し、廃止時に番号を解放しない。
- 優先度は着手順の目安、依存関係は着手・統合の条件として別々に扱う。依存グラフに循環を作らない。
- 新規登録時はユーザーと合意した目的、範囲、完了条件、依存関係を個別文書に定義する。未確定事項は明記する。
- 完了済みの行も履歴として残す。追加・修正・登録は管理系等のマイルストーンのマージで反映する。
