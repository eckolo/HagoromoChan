using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

// An independent, currently observed send source may contribute wait counts.
// Unknown/ambiguous/failure are attention states, never active wait. This
// boundary also allows a later external sender to join the same display.
internal readonly record struct AdditionalConnectionActivity(bool Observed, int Queued, int Awaiting, int Checking,
    int Unknown, int Ambiguous, int Rejected)
{
    public bool Active => Observed && (Queued > 0 || Awaiting > 0 || Checking > 0);
    public bool Attention => Observed && (Unknown > 0 || Ambiguous > 0 || Rejected > 0);
}

// A short, source-classified line for the narrow status window. Its full
// explanation remains available without making it a compact paragraph.
internal sealed record ConnectionStatusNotice(string Label, string Value, string FullText)
{
    public string Display => $"{Label}：{Value}";
}

internal sealed record ConnectionStatusPresentation(string Connection, bool LocallySubscribed, string Queue,
    bool Waiting, string Error, bool RetryAvailable, string Warnings, int Unread, bool OpenInput,
    string RuntimeSummary, string RuntimeDetails, string CloudSummary, string CloudDetails,
    bool ShouldShowCompact)
{
    internal string ConnectionDisplay { get; init; } = "";
    internal string QueueDisplay { get; init; } = "";
    internal string ErrorDisplay { get; init; } = "";
    internal string WarningDisplay { get; init; } = "";
    internal string RuntimeDisplayDetails { get; init; } = "";
    internal string CloudDisplaySummary { get; init; } = "";
    internal string CloudDisplayDetails { get; init; } = "";
    internal static ConnectionStatusPresentation Create(RelayStatus? lastRelay, bool pollFailed, bool sending,
        string? error, string warnings, int unread, bool openInput, string runtimeSummary, string runtimeDetails,
        bool runtimeProblem, bool preferencesProblem, string? cloudSummary, string? cloudDetails,
        AdditionalConnectionActivity additional = default,
        IReadOnlyList<ConnectionStatusNotice>? notices = null, string? runtimeDisplayDetails = null,
        string? cloudDisplaySummary = null, string? cloudDisplayDetails = null)
    {
        // The last successful status may still be needed for the negotiated
        // sending protocol. It is not a current observation after a failed poll.
        var relay = pollFailed ? null : lastRelay;
        var connection = pollFailed ? "ローカル中継に接続できません"
            : relay is null ? "接続を確認しています"
            : relay.Subscribed ? "購読有効（ローカル中継）" : "羽衣ちゃんの購読待ち（中継は応答あり）";
        var queue = new List<string>();
        var queueRows = new List<string>();
        var warningRows = new List<string>();
        if (!string.IsNullOrWhiteSpace(warnings)) warningRows.Add("通知：あり");
        foreach (var notice in notices ?? [])
        {
            warningRows.Add(notice.Display);
            warnings = Join(warnings, notice.FullText);
        }
        if (relay is not null || additional.Observed)
        {
            var queued = (long)(relay?.QueuedCount ?? 0) + (additional.Observed ? additional.Queued : 0);
            var awaiting = (long)(relay?.AwaitingReplyCount ?? 0) + (additional.Observed ? additional.Awaiting : 0);
            queue.Add($"送信待ち {queued} 件　返信待ち {awaiting} 件");
            queueRows.Add($"送信待ち：{queued}件");
            queueRows.Add($"返信待ち：{awaiting}件");
        }
        if (relay is null)
        {
            queue.Add("中継の送信・返信状態は未確認");
            queueRows.Add("中継件数：未確認");
        }
        if (sending)
        {
            queue.Add("送信受付を確認中…");
            queueRows.Add("送信受付：確認中");
        }
        if (additional.Observed)
        {
            if (additional.Checking > 0)
            {
                queue.Add($"受付確認中 {additional.Checking} 件");
                queueRows.Add($"受付確認中：{additional.Checking}件");
            }
            if (additional.Unknown > 0)
            {
                queue.Add($"成否不明 {additional.Unknown} 件");
                warningRows.Add($"送信：成否不明 {additional.Unknown}件");
                warnings = Join(warnings, "成否不明の要求は自動再送しません。");
            }
            if (additional.Ambiguous > 0)
            {
                queue.Add($"関連先不明 {additional.Ambiguous} 件");
                warningRows.Add($"関連先：不明 {additional.Ambiguous}件");
                warnings = Join(warnings, "関連先不明の要求は対応する応答が確定していません。");
            }
            if (additional.Rejected > 0)
            {
                queue.Add($"送信失敗 {additional.Rejected} 件");
                warningRows.Add($"送信：失敗 {additional.Rejected}件");
                warnings = Join(warnings, "送信失敗の内訳は各要求の状態を参照できます。");
            }
        }
        var waiting = sending || relay is { } current && (current.QueuedCount > 0 || current.AwaitingReplyCount > 0)
            || additional.Active;
        var retry = relay is { QueuedCount: > 0 } && !string.IsNullOrWhiteSpace(relay.LastError);
        var shouldShow = runtimeProblem || pollFailed || relay is { Subscribed: false } || waiting
            || preferencesProblem || !string.IsNullOrWhiteSpace(warnings) || !string.IsNullOrWhiteSpace(error)
            || unread > 0 || !string.IsNullOrWhiteSpace(cloudSummary);
        return new(connection, relay?.Subscribed == true, Join(queue.ToArray()), waiting, error ?? "", retry,
            warnings, unread, openInput, runtimeSummary, runtimeDetails, cloudSummary ?? "", cloudDetails ?? "",
            shouldShow)
        {
            ConnectionDisplay = pollFailed ? "中継：疎通不可" : relay is null ? "接続：未確認"
                : relay.Subscribed ? "購読：有効" : "購読：待ち",
            QueueDisplay = Join(queueRows.ToArray()),
            ErrorDisplay = string.IsNullOrWhiteSpace(error) ? "" : pollFailed ? "障害：中継疎通" : "配信：エラー",
            WarningDisplay = Join(warningRows.ToArray()),
            RuntimeDisplayDetails = runtimeDisplayDetails ?? runtimeDetails,
            CloudDisplaySummary = cloudDisplaySummary ?? cloudSummary ?? "",
            CloudDisplayDetails = cloudDisplayDetails ?? cloudDetails ?? ""
        };
    }

    internal string CopyText => Join(Connection, Queue, Error, Warnings, Unread > 0 ? $"新着 {Unread}" : "",
        CloudDetails, RuntimeDetails);

    private static string Join(params string[] values) =>
        string.Join(Environment.NewLine, values.Where(value => !string.IsNullOrWhiteSpace(value)));
}
