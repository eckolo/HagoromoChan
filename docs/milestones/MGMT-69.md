# MGMT-69 自動検査ログの標準レベル化

- 2026年12月6日 JST、利用者の依頼。MGMT-68 の二値の名称を .NET の標準的な最小レベル指定に置き換える。[.NET のログレベル](https://learn.microsoft.com/dotnet/core/extensions/logging#log-levels)に準拠した順序とし、新たなパッケージは使わない。
- 対象枝: `milestone/MGMT-69-standard-test-log-level`、分岐元 `e057847c3f5826dbcc4c7a17a383d5d7ccff43db`、担当 AI。
- `Trace / Debug / Information / Warning / Error / Critical / None`。既定は従来の `Trace`。旧 `Normal` の代わりに `Information`。子テストの明示的なレベル付き診断ログにのみ適用し、結果行・標準エラー・終了コード・ビルド出力をフィルタしない。テスト本体と結果の判定方法は変更しない。
- 検証: Linux PowerShell 7.6.10 で実行入口に7段階の合成診断を通し、成功・失敗、未指定時、標準エラー、ネイティブ終了とランナー終了、旧値の拒否を確認。Windows PowerShellでの実行は未実施。製品本体のビルドは対象外。
- 2親マージとmain読戻しの成立時に完了。

- 追補（MGMT-70）: 2026年12月6日 JST、利用者提供のWindows PowerShell実行ログ（`f90128a85c11a59ed5da6dfffdcaa6e741697bad`）で `WindowsLayout.RenderedHistory -LogLevel Information` のTRACE非表示、元のPASS行、ビルド・実行・最終終了コード0を確認。
