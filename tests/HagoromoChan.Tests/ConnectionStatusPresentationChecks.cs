using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class ConnectionStatusPresentationChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void ObservationAndDisplay()
    {
        ConnectionStatusPresentation View(RelayStatus? status, bool failed = false, bool sending = false,
            int unread = 0, string? warning = null, string? error = null, AdditionalConnectionActivity extra = default) =>
            ConnectionStatusPresentation.Create(status, failed, sending, error, warning ?? "", unread,
                false, "", "管理の詳細", false, false, "", "同期の詳細", extra);
        var cases = new[]
        {
            (Queued: 0, Awaiting: 0, Wait: false),
            (Queued: 2, Awaiting: 0, Wait: true),
            (Queued: 0, Awaiting: 3, Wait: true),
            (Queued: 2, Awaiting: 3, Wait: true)
        };
        foreach (var (queued, awaiting, wait) in cases)
        {
            var relay = new RelayStatus("hagoromo-mini", true, null, queued, awaiting, null);
            var view = View(relay);
            Require(view.Waiting == wait && view.ShouldShowCompact == wait && view.LocallySubscribed &&
                view.Queue == $"送信待ち {queued} 件　返信待ち {awaiting} 件" &&
                view.QueueDisplay == $"送信待ち：{queued}件{Environment.NewLine}返信待ち：{awaiting}件" &&
                view.CopyText.Contains(view.Queue) && view.CopyText.Contains("管理の詳細") && view.CopyText.Contains("同期の詳細"),
                "One observation drives both wait and full detail, including zero counts.");
        }
        var active = new RelayStatus("hagoromo-mini", true, null, 2, 3, "配信障害");
        var together = View(active, unread: 4, warning: "添付警告", error: "配信障害");
        Require(together.Waiting && together.Unread == 4 && together.RetryAvailable && together.ShouldShowCompact &&
            together.CopyText.Contains("配信障害") && together.CopyText.Contains("添付警告") && together.CopyText.Contains("新着 4"),
            "Waiting, actual error, warnings and unread are independent, including retry.");
        // The same older RelayStatus is deliberately retained to negotiate
        // capabilities. Failure invalidates its state and its wait counts.
        var failed = View(active, failed: true, unread: 4, error: "疎通失敗");
        Require(!failed.Waiting && !failed.RetryAvailable && !failed.LocallySubscribed &&
            failed.Connection.Contains("接続できません") && failed.Queue.Contains("未確認") &&
            !failed.Queue.Contains("2 件") && !failed.Queue.Contains("3 件") &&
            !failed.CopyText.Contains("購読有効") && failed.CopyText.Contains("疎通失敗") && failed.Unread == 4,
            "A failed poll must not reuse old active counts, subscription, retry or copy text.");
        var localSending = View(active, failed: true, sending: true, error: "疎通失敗");
        Require(localSending.Waiting && localSending.Queue.Contains("送信受付") && localSending.Queue.Contains("未確認") &&
            !localSending.Queue.Contains("2 件"), "An independently observed send call is active even when relay counts are unknown.");
        var recovered = View(active with { QueuedCount = 0, AwaitingReplyCount = 0, LastError = null });
        Require(!recovered.Waiting && recovered.LocallySubscribed && !recovered.ShouldShowCompact && !recovered.RetryAvailable &&
            recovered.Queue == "送信待ち 0 件　返信待ち 0 件", "Recovery uses the new zero observation.");
        var unsubscribed = View(active with { Subscribed = false, QueuedCount = 0, AwaitingReplyCount = 0, LastError = null });
        Require(!unsubscribed.Waiting && unsubscribed.ShouldShowCompact && !unsubscribed.LocallySubscribed,
            "Subscription absence is not a request waiting for a reply.");
        var attentionOnly = View(null, extra: new(true, 0, 0, 0, 2, 3, 1));
        Require(!attentionOnly.Waiting && attentionOnly.ShouldShowCompact &&
            attentionOnly.Queue.Contains("成否不明 2 件") &&
            attentionOnly.WarningDisplay.Contains("送信：成否不明 2件") &&
            attentionOnly.WarningDisplay.Contains("関連先：不明 3件") && attentionOnly.WarningDisplay.Contains("送信：失敗 1件") &&
            !attentionOnly.CopyText.Contains("確認が必要") && !attentionOnly.WarningDisplay.Contains("自動確認中") &&
            attentionOnly.Warnings.Contains("自動再送しません") &&
            attentionOnly.Queue.Contains("中継の送信・返信状態は未確認"),
            "Uncertain outcomes and rejection attract attention but are not active waiting.");
        var independentExtra = View(active, failed: true, extra: new(true, 4, 5, 1, 0, 0, 0));
        Require(independentExtra.Waiting && independentExtra.Queue.Contains("送信待ち 4 件　返信待ち 5 件") &&
            independentExtra.Queue.Contains("受付確認中 1 件") && independentExtra.Queue.Contains("未確認") &&
            !independentExtra.Queue.Contains("送信待ち 6 件"), "Other observed activity must not aggregate stale relay counts.");

        var notices = new[] {
            new ConnectionStatusNotice("表示設定", "警告あり", "設定の長い原因説明。保存先は従来どおり保持します。"),
            new ConnectionStatusNotice("送信接続", "未確認", "選択中の接続は確認できません。下書きを保持します。")
        };
        var structured = ConnectionStatusPresentation.Create(active, false, false, "配信の長い詳細", "", 4,
            true, "管理：注意", "長い管理詳細", true, false, "同期中", "同期の長い説明",
            notices: notices, runtimeDisplayDetails: "管理：注意", cloudDisplaySummary: "一覧：同期中",
            cloudDisplayDetails: "履歴未照合：9件");
        Require(structured.ConnectionDisplay == "購読：有効" && structured.ErrorDisplay == "配信：エラー" &&
            structured.WarningDisplay == $"表示設定：警告あり{Environment.NewLine}送信接続：未確認" &&
            structured.CloudDisplayDetails == "履歴未照合：9件" &&
            structured.RuntimeDisplayDetails == "管理：注意" &&
            notices.All(notice => structured.CopyText.Contains(notice.FullText)) &&
            structured.CopyText.Contains("配信の長い詳細") && structured.CopyText.Contains("同期の長い説明"),
            "Narrow display rows are separately structured; full copy retains every explanation.");
        var cloudView = new CloudReadView(Guid.NewGuid(), "chatgpt", "fixture-owner", true, false, null,
            [new("t", new CloudConversationMetadata(new("chatgpt", "fixture-owner", "one"), "chat", "名称",
                true, null, null, DateTimeOffset.UnixEpoch, null, null) with { TitleVersionUnverified = true })],
            [], []) with { PendingRefreshCount = 9, CatalogNotice = "提供元が返した長い一覧説明です。" };
        var cloudStatus = CloudSyncStatus.FromView(cloudView);
        Require(cloudStatus.DisplaySummary.Contains("一覧：同期中") &&
            cloudStatus.DisplaySummary.Contains("履歴未照合：9件") &&
            cloudStatus.DisplayDetails.Contains("照合済名の版差：1件") &&
            cloudStatus.DisplayDetails.Contains("発言日時未確認：1件") &&
            cloudStatus.DisplayDetails.Contains("一覧：補足あり") &&
            !cloudStatus.DisplayDetails.Contains("提供元が返した") &&
            cloudStatus.Details.Contains("会話名照合済み・取得元版差") && cloudStatus.Details.Contains("提供元が返した"),
            "The same cloud observations drive short rows and complete details without implying missing-title work.");
    }
}
