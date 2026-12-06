# MGMT-70 自動検査のREADME実行例を統一

- 2026年12月6日 JST、利用者の依頼。READMEの全件実行・Core個別実行・Windows描画実行の3例すべてで `-LogLevel Information` を指定。実行しない `-List` とスクリプト自体の既定の `Trace` は変更しない。
- 分岐元 `f90128a85c11a59ed5da6dfffdcaa6e741697bad`、担当 AI。差分はREADMEと管理文書のみ。
- READMEの実行例全3件の指定を照合。利用者のWindowsログで描画テストの合格とTRACE非表示を確認（MGMT-69追補）。文書変更のため再実行は不要。
- 2親マージとmain読戻しで完了。
