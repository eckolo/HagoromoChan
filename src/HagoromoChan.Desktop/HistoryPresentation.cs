using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

// The header order is a single display contract. A button's present/visible
// state is independent of its placement class; a disabled permanent control
// still occupies its normal place.
internal enum HistoryHeaderAction { Read, Format, Images, Disclosure, Bookmark, Copy }

internal enum HistoryHeaderVisibility
{
    TemporaryOnMatchingCards,
    TemporaryOnAllCards,
    PersistentOnMatchingCards,
    PersistentOnAllCards
}

internal static class HistoryHeaderOrder
{
    internal static IReadOnlyList<(HistoryHeaderAction Action, HistoryHeaderVisibility Group)> Definitions { get; } =
        Array.AsReadOnly(new (HistoryHeaderAction, HistoryHeaderVisibility)[]
        {
            (HistoryHeaderAction.Read, HistoryHeaderVisibility.TemporaryOnMatchingCards),
            (HistoryHeaderAction.Format, HistoryHeaderVisibility.PersistentOnMatchingCards),
            (HistoryHeaderAction.Images, HistoryHeaderVisibility.PersistentOnMatchingCards),
            (HistoryHeaderAction.Disclosure, HistoryHeaderVisibility.PersistentOnMatchingCards),
            (HistoryHeaderAction.Bookmark, HistoryHeaderVisibility.PersistentOnAllCards),
            (HistoryHeaderAction.Copy, HistoryHeaderVisibility.PersistentOnAllCards)
        });

    // Stable ordering preserves declared relative order within each class.
    internal static HistoryHeaderAction[] LeftToRight(IEnumerable<HistoryHeaderAction> included)
    {
        var present = included.ToHashSet();
        return Definitions.OrderBy(item => item.Group).Select(item => item.Action)
            .Where(present.Contains).ToArray();
    }
}

// Protection uses one snapshot of the previous range, not the new results of
// auto-collapse. UI visibility and read receipts are deliberately separate.
internal sealed class HistoryPresentation
{
    public const int DefaultPreviewLines = 3;
    public const int MinimumPreviewLines = 2;
    public const int MaximumPreviewLines = 5;

    private HashSet<string> _protected = new(StringComparer.Ordinal);
    private readonly HashSet<string> _manual = new(StringComparer.Ordinal);
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);

    internal sealed record LayoutSnapshot(HashSet<string> Protected, HashSet<string> Open, HashSet<string> Manual, string? Oldest);

    internal LayoutSnapshot CaptureLayout() => new(new(_protected, StringComparer.Ordinal), new(_open, StringComparer.Ordinal),
        new(_manual, StringComparer.Ordinal), OldestProtectedId);

    internal void RestoreLayout(LayoutSnapshot snapshot)
    {
        _protected = new(snapshot.Protected, StringComparer.Ordinal);
        _open.Clear();
        _open.UnionWith(snapshot.Open);
        _manual.Clear();
        _manual.UnionWith(snapshot.Manual);
        OldestProtectedId = snapshot.Oldest;
    }

    public static int NormalizePreviewLines(int value) =>
        value is >= MinimumPreviewLines and <= MaximumPreviewLines ? value : DefaultPreviewLines;

    public string? OldestProtectedId { get; private set; }

    public bool IsCollapsed(string id) => _manual.Contains(id) ||
        (!_protected.Contains(id) && !_open.Contains(id));

    public void Collapse(string id)
    {
        _open.Remove(id);
        // Outside the protected range, the default is already collapsed.
        if (_protected.Contains(id)) _manual.Add(id);
    }

    public void Expand(string id)
    {
        _manual.Remove(id);
        _open.Add(id);
    }

    public void Recalculate(IEnumerable<string> newestFirst,
        Func<string, bool, double> height, double budget, IReadOnlySet<string> displayed, double minimumCard = 0)
    {
        var previous = _protected;
        var next = new HashSet<string>(StringComparer.Ordinal);
        OldestProtectedId = null;
        foreach (var id in newestFirst)
        {
            var size = height(id, _manual.Contains(id));
            if (next.Count > 0 && Math.Max(size, minimumCard) > budget) break;
            next.Add(id); // the latest always remains readable through native scroll
            OldestProtectedId = id;
            budget -= size;
            if (budget <= 0) break;
        }

        foreach (var id in displayed)
            if (previous.Contains(id) && !next.Contains(id) && !_manual.Contains(id))
                _open.Add(id);

        _protected = next;
    }

    public void LeftDisplay(IEnumerable<string> ids)
    {
        // Protection already keeps recent cards open; a temporary opening
        // must not outlive display and later revive a now-older card.
        _open.ExceptWith(ids);
    }

    public void KeepOnly(IReadOnlySet<string> ids)
    {
        _protected.IntersectWith(ids);
        _manual.IntersectWith(ids);
        _open.IntersectWith(ids);
    }
}

internal enum HistoryIdleStage { Normal, Dimmed, Hidden }

internal sealed class HistoryIdlePresentation
{
    public const int DefaultMinutes = 3;
    public static IReadOnlyList<int> Choices { get; } = Array.AsReadOnly(new[] { 2, DefaultMinutes, 5, 0 });
    public int Minutes { get; private set; } = DefaultMinutes;
    public HistoryIdleStage Stage { get; private set; }
    private HistoryIdleStage _elapsedStage;

    public static int NormalizeMinutes(int minutes) => Choices.Contains(minutes) ? minutes : DefaultMinutes;

    public void Configure(int minutes)
    {
        Minutes = NormalizeMinutes(minutes);
        Restart();
    }

    public void Restart() => Stage = _elapsedStage = HistoryIdleStage.Normal;

    public void Interact()
    {
        // Pausing the countdown does not fetch old pages. Navigation does.
        _elapsedStage = HistoryIdleStage.Normal;
        if (Stage == HistoryIdleStage.Dimmed) Restart();
    }

    public bool ProtectVisibleBookmark()
    {
        if (Stage == HistoryIdleStage.Normal) return false;
        Stage = HistoryIdleStage.Normal; // no change to the elapsed stage or actual input clock
        return true;
    }

    public bool Advance(TimeSpan idle, bool protectHistory = false)
    {
        if (Minutes == 0) return false;
        var next = idle >= TimeSpan.FromMinutes(Minutes) ? HistoryIdleStage.Hidden :
            idle >= TimeSpan.FromMinutes(Minutes - 1) ? HistoryIdleStage.Dimmed : HistoryIdleStage.Normal;
        var historyStage = protectHistory || Stage == HistoryIdleStage.Hidden ? Stage : next;
        var changed = next != _elapsedStage || Stage != historyStage;
        _elapsedStage = next;
        Stage = historyStage;
        return changed;
    }

    public HistoryIdleStage RowStage(int index, int protectedStart, bool ignoreTemporaryProtection = false) =>
        index >= protectedStart ? HistoryIdleStage.Normal : ignoreTemporaryProtection ? _elapsedStage : Stage;

    public static bool HasVisibleBookmark(IReadOnlySet<string> bookmarks, IEnumerable<string> offered) =>
        offered.Any(bookmarks.Contains);

    public HistoryIdleStage ComposerStage(bool protectInput, bool hasHistoryScope, IEnumerable<HistoryIdleStage> offered)
    {
        if (protectInput || Minutes == 0) return HistoryIdleStage.Normal;
        // Lower enum values have higher display priority. Ignore rows not
        // offered by the current layout, including unread in other views.
        return offered.DefaultIfEmpty(hasHistoryScope && Stage == HistoryIdleStage.Hidden
            ? HistoryIdleStage.Hidden : _elapsedStage).Min();
    }

    public static int ProtectedStart(IReadOnlyList<HistoryRow> view, IReadOnlySet<string> unread)
    {
        // Work only with the active projection, not other thread details.
        // In the grouped view an unread preview also protects its summary.
        var unreadThreads = view.Where(row => row.ThreadId is not null &&
            !row.IsSummary && unread.Contains(row.Id)).Select(row => row.ThreadId).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < view.Count; i++)
        {
            var row = view[i];
            if (row.IsSummary ? unreadThreads.Contains(row.ThreadId) : unread.Contains(row.Id))
                return i;
        }
        return view.Count; // without unread, there is no protected suffix
    }
}

internal sealed record HistoryRow(string Id, HagoromoChan.Contracts.ChatMessage? Message,
    string? ThreadId, string? Title, string? Excerpt)
{
    public bool IsSummary => Message is null;
    // View-only: an original, observed message time is never a list revision,
    // membership change, or locally observed/synchronized time. Only summaries use it.
    public DateTimeOffset? LatestMessageAt { get; init; }
    public bool ShowsThreadTitle => Title is not null;
    public bool IsStandaloneThreadCard { get; init; }
    public CloudConversationThread? CloudThread { get; init; }
    public CloudHistoryEntry? CloudEntry { get; init; }
    public int CloudUnreadOutsideRangeCount { get; init; }
    public bool CloudSortTimeProvisional { get; init; }
    public bool CloudBodyUnavailable => CloudEntry is { BodyComplete: false };
    public bool LocalCloudSubmission { get; init; }
    public CloudSendStopReason? LocalCloudStopReason { get; init; }
    public bool Bookmarkable => !LocalCloudSubmission && (CloudEntry is null || CloudEntry is { Role: "user", BodyComplete: true } ||
        CloudEntry is { HasCompleteFinalAnswer: true });
    public bool CloudBookmarkCacheOnly { get; init; }
}

// The provider's role does not identify the individual who authored a
// request: a Dot (or another authorized client) can send a user-role message.
// Keep role, actual author provenance, and conversation type distinct.
internal static class CloudConversationLabels
{
    public static string Title(CloudConversationThread thread)
    {
        if (thread.Metadata.Title is { } title) return title;
        var id = thread.Metadata.Identity.ConversationId;
        return "会話名未取得（" + id[Math.Max(0, id.Length - 8)..] + "）";
    }

    public static string Kind(CloudConversationThread thread) =>
        thread.Metadata.Kind == "work" ? "Work" : "Chat";

    public static string Project(CloudConversationThread thread)
    {
        var metadata = thread.Metadata;
        return !metadata.ProjectKnown ? "プロジェクト：所属未確認" :
            metadata.ProjectId is null ? "プロジェクトなし" :
            "プロジェクト：" + (metadata.ProjectName ?? "名称未取得");
    }

    public static string Subtitle(CloudConversationThread thread) =>
        Kind(thread) + "　" + Project(thread) +
        (thread.Metadata.TitleUnverified ? "　会話名未照合" : "");

    public static string HistorySubtitle(HistoryRow row)
    {
        if (row.CloudThread is not { } cloud) return "";
        var phase = row.CloudEntry is { Role: "assistant", FinalAssistantAnswer: false } evidence
            ? evidence.FinalityKnown == true ? "　途中応答" : "　回答確定未確認" : "";
        // Lead with the evidence qualification so a very long project name
        // cannot push it past the visible width. All ordinary label ordering
        // remains the same when no additional cached evidence is supplied.
        return (row.CloudBookmarkCacheOnly ? "保存済み本文（現版未照合）　" : "") + Subtitle(cloud) + phase;
    }

    public static string Role(CloudConversationThread thread, string role) => role switch
    {
        "user" => "依頼",
        "assistant" => Kind(thread) + "回答",
        _ => "お知らせ"
    };

    public static string RoleExplanation(CloudConversationThread thread, string role) =>
        role == "user" ? "依頼（発信者の個人名は提供元で未確認）" : Role(thread, role);
}

// Compact status describes the verified local reader state, not Work thinking
// or a complete history. Keep this separate from Dot reply/unread state.
internal sealed record CloudSyncStatus(string Phase, string Summary, string Details, bool NeedsAttention)
{
    internal string DisplaySummary { get; init; } = Summary;
    internal string DisplayDetails { get; init; } = Details;
    public static CloudSyncStatus ConnectionRetry { get; } = new("connection_retry",
        "Chat／Work\n接続を再確認中", "クラウド会話の接続を再確認中", true)
    { DisplaySummary = "Chat／Work\n接続：再確認中", DisplayDetails = "Chat／Work\n接続：再確認中" };

    public static CloudSyncStatus FromView(CloudReadView view)
    {
        var historyRunning = view.States.Count(state => state.Loading);
        var historyFailed = view.States.Count(state => state.ReadFailed && !state.Loading);
        var historyGaps = view.States.Count(state => state.HistoryMayHaveGaps);
        var phase = view.CatalogRunning ? (view.CatalogComplete ? "recent" : "initial") :
            view.CatalogReadFailed || view.RecentScanState == "failed" ? "retry" :
            !view.CatalogComplete ? "continuation" : "complete";
        string? label = phase switch
        {
            "recent" => "更新確認中",
            "initial" => "一覧同期中",
            "retry" => "一覧取得失敗\n再試行待ち",
            "continuation" => "一覧続行待ち",
            _ => null
        };
        var history = historyRunning > 0 ? $"履歴取得中 {historyRunning} 件" : null;
        var failed = historyFailed > 0 ? $"履歴取得失敗 {historyFailed} 件" : null;
        var gaps = historyGaps > 0 ? $"履歴欠損可能性 {historyGaps} 件" : null;
        var pending = view.PendingRefreshCount > 0 ? $"履歴未照合 {view.PendingRefreshCount} 件" : null;
        var missingTitles = view.Catalog.Count(c => c.Metadata.Title is null);
        var unverifiedTitles = view.Catalog.Count(c => c.Metadata.TitleUnverified);
        var independentlyMatchedTitles = view.Catalog.Count(c => c.Metadata.TitleVersionUnverified && !c.Metadata.TitleUnverified);
        var titleUnverified = unverifiedTitles > 0 ? $"会話名未照合 {unverifiedTitles} 件" : null;
        var missingProjects = view.Catalog.Count(c => !c.Metadata.ProjectKnown ||
            c.Metadata.ProjectId is not null && c.Metadata.ProjectName is null);
        var missingTimes = view.Catalog.Count(c => c.Metadata.LatestMessageAt is null);
        // Only show outstanding work, never the cumulative number received.
        // A complete, quiet reader must not keep the ordinary status window
        // visible merely because its authenticated session is alive.
        var titles = view.CatalogComplete && missingTitles > 0 ? $"会話名未取得\n{missingTitles} 件" : null;
        var active = new[] { label, history, failed, pending, gaps, titles, titleUnverified }.Where(value => value is not null).ToArray();
        var summary = active.Length == 0 ? "" : string.Join("\n", new[] { "Chat／Work" }.Concat(active));
        // Detail is explicitly requested; missing latest message time can be
        // normal for unopened conversations, so it never keeps compact open.
        var details = string.Join("\n", new[] {
            summary.Length != 0 ? summary : "Chat／Work",
            phase == "complete" ? "一覧取得完了" : null,
            independentlyMatchedTitles > 0 ? $"会話名照合済み・取得元版差\n{independentlyMatchedTitles} 件" : null,
            view.RecentScanState == "bounded" ? "最近の更新は一部確認" : null,
            !view.CatalogComplete && missingTitles > 0 ? $"会話名未取得\n{missingTitles} 件" : null,
            missingTimes > 0 ? $"発言日時未確認\n{missingTimes} 件" : null,
            missingProjects > 0 ? $"プロジェクト未確認\n{missingProjects} 件" : null,
            view.CatalogNotice }.Where(value => !string.IsNullOrWhiteSpace(value)));
        // Keep the original full status for copy/tooltips and derive short
        // rows from the same counts, not by truncating the original text.
        string? displayPhase = phase switch
        {
            "recent" => "一覧：更新確認中",
            "initial" => "一覧：同期中",
            "retry" => "一覧：取得失敗\n再試行：待ち",
            "continuation" => "一覧：続行待ち",
            _ => null
        };
        var compactRows = new[] { displayPhase,
            historyRunning > 0 ? $"履歴取得中：{historyRunning}件" : null,
            historyFailed > 0 ? $"履歴取得失敗：{historyFailed}件" : null,
            view.PendingRefreshCount > 0 ? $"履歴未照合：{view.PendingRefreshCount}件" : null,
            historyGaps > 0 ? $"履歴欠損可能性：{historyGaps}件" : null,
            view.CatalogComplete && missingTitles > 0 ? $"会話名未取得：{missingTitles}件" : null,
            unverifiedTitles > 0 ? $"会話名未照合：{unverifiedTitles}件" : null
        }.Where(value => value is not null).ToArray();
        var displaySummary = compactRows.Length == 0 ? "" : string.Join("\n", new[] { "Chat／Work" }.Concat(compactRows));
        var displayDetails = string.Join("\n", new[] {
            displaySummary.Length != 0 ? displaySummary : "Chat／Work",
            phase == "complete" ? "一覧：取得完了" : null,
            independentlyMatchedTitles > 0 ? $"照合済名の版差：{independentlyMatchedTitles}件" : null,
            view.RecentScanState == "bounded" ? "最近の更新：一部確認" : null,
            !view.CatalogComplete && missingTitles > 0 ? $"会話名未取得：{missingTitles}件" : null,
            missingTimes > 0 ? $"発言日時未確認：{missingTimes}件" : null,
            missingProjects > 0 ? $"所属未確認：{missingProjects}件" : null,
            !string.IsNullOrWhiteSpace(view.CatalogNotice) ? "一覧：補足あり" : null
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        // Opening a new busy/error phase can show the status once, but each
        // progress count/revision must not override an explicit dismissal.
        return new(phase + (historyRunning > 0 ? ":history" : "") + (historyFailed > 0 ? ":failed" : "") +
            (gaps is not null ? ":gaps" : "") + (titles is not null || titleUnverified is not null ? ":metadata" : ""), summary, details, active.Length != 0)
        { DisplaySummary = displaySummary, DisplayDetails = displayDetails };
    }
}

// A summary has a view-only key and never participates in message receipts.
internal static class ConversationHistory
{
    public static HistoryRow[] Project(IReadOnlyList<HagoromoChan.Contracts.ChatMessage> source,
        IReadOnlySet<string> unread, bool chronological, string? openedThread,
        IReadOnlyList<CloudConversationThread>? cloudThreads = null,
        IReadOnlyList<CloudCachedMessage>? cloudMessages = null,
        IReadOnlyList<CloudUnreadOutsideRange>? cloudUnreadOutsideRange = null,
        IReadOnlySet<string>? bookmarks = null,
        IReadOnlyList<CloudCachedMessage>? cloudBookmarkMessages = null,
        IReadOnlyList<CloudSendStatus>? cloudSends = null)
    {
        if (cloudThreads is { Count: > 0 })
            return ProjectWithCloud(source, unread, chronological, openedThread, cloudThreads, cloudMessages ?? [],
                cloudUnreadOutsideRange ?? [], bookmarks, cloudBookmarkMessages ?? [], cloudSends ?? []);

        var ordered = source.OrderBy(m => m.CreatedAt).ThenBy(m => m.Sequence).ToArray();
        var groups = ordered.Where(m => m.Thread is not null)
            .GroupBy(m => m.Thread!.ThreadId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var titles = groups.ToDictionary(g => g.Key, g =>
            g.Value.OrderByDescending(m => m.Sequence).Select(m => m.ThreadTitle)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
            ?? Excerpt(g.Value.MinBy(m => m.Thread!.Position)!.Text), StringComparer.Ordinal);

        HistoryRow MessageRow(HagoromoChan.Contracts.ChatMessage m) =>
            new(m.Id, m, m.Thread?.ThreadId, m.Thread is { } member ? titles[member.ThreadId] : null, null);

        if (openedThread is not null)
            return groups.TryGetValue(openedThread, out var detail)
                ? detail.OrderBy(m => m.Thread!.Position).Select(MessageRow).ToArray() : [];
        if (chronological)
            return ordered.Select(MessageRow).ToArray();

        var latest = groups.ToDictionary(g => g.Value[^1].Id, g => g.Key, StringComparer.Ordinal);
        var rows = new List<HistoryRow>();
        foreach (var message in ordered)
        {
            if (message.Thread is not { } member)
                rows.Add(MessageRow(message));
            else if (groups[member.ThreadId].Length == 1)
                rows.Add(MessageRow(message) with { IsStandaloneThreadCard = true });
            else if (latest.TryGetValue(message.Id, out var thread))
            {
                rows.Add(new HistoryRow("thread:" + thread, null, thread, titles[thread], Excerpt(message.Text))
                { LatestMessageAt = message.CreatedAt });
                rows.AddRange(groups[thread].Where(m => unread.Contains(m.Id) || bookmarks?.Contains(m.Id) == true).Select(MessageRow));
            }
        }
        return rows.ToArray();
    }

    // Empty cloud conversations have an actual selectable metadata row,
    // not a fictional message. For the timeline, keep a summary and its
    // unread cards together when inserting foreign threads by original time.
    private static HistoryRow[] ProjectWithCloud(IReadOnlyList<ChatMessage> source,
        IReadOnlySet<string> unread, bool chronological, string? openedThread,
        IReadOnlyList<CloudConversationThread> catalog, IReadOnlyList<CloudCachedMessage> messages,
        IReadOnlyList<CloudUnreadOutsideRange> outside, IReadOnlySet<string>? bookmarks,
        IReadOnlyList<CloudCachedMessage> bookmarkMessages, IReadOnlyList<CloudSendStatus> cloudSends)
    {
        var threads = catalog.ToDictionary(t => t.ThreadId, StringComparer.Ordinal);
        var groups = messages.Where(m => threads.ContainsKey(m.ThreadId))
            .GroupBy(m => m.ThreadId).ToDictionary(g => g.Key, g => g
                .OrderBy(m => m.Entry.CreatedAt).ThenBy(m => m.Entry.SourceOrder ?? -1)
                .ThenBy(m => m.Entry.SourceMessageId, StringComparer.Ordinal).ToArray());
        string Title(CloudConversationThread thread) => CloudConversationLabels.Title(thread);
        HistoryRow[] Rows(CloudConversationThread thread, bool includeBookmarks = false)
        {
            var cached = groups.GetValueOrDefault(thread.ThreadId) ?? [];
            if (includeBookmarks)
                cached = bookmarkMessages.Where(m => m.ThreadId == thread.ThreadId && bookmarks?.Contains(m.MessageId) == true)
                    .Concat(cached).DistinctBy(m => m.MessageId, StringComparer.Ordinal)
                    .OrderBy(m => m.Entry.CreatedAt).ThenBy(m => m.Entry.SourceOrder ?? -1)
                    .ThenBy(m => m.Entry.SourceMessageId, StringComparer.Ordinal).ToArray();
            var rows = cached.Select((item, index) =>
            {
                // This is a display projection, not a Dot store or receipt.
                var displayedBody = item.Entry.BodyComplete ? item.Entry.Text :
                    string.IsNullOrEmpty(item.Entry.BodyPreview) ? "本文取得不可（提供元が省略）" :
                        "本文未取得（提供元プレビュー）\n" + item.Entry.BodyPreview;
                var message = new ChatMessage(index + 1L, item.MessageId, item.Entry.Role, displayedBody,
                    null, item.Entry.CreatedAt)
                {
                    Thread = new ThreadMembership(thread.ThreadId, index + 1L),
                    ThreadTitle = Title(thread)
                };
                return new HistoryRow(message.Id, message, thread.ThreadId, Title(thread), null)
                {
                    CloudThread = thread,
                    CloudEntry = item.Entry,
                    CloudBookmarkCacheOnly = includeBookmarks && !messages.Any(original =>
                        original.MessageId == item.MessageId && original.Entry == item.Entry)
                };
            });
            // A receipt is presentation data, never CloudCachedMessage.
            // It can be copied but cannot be bookmarked, read or used as a provider cursor.
            var localInputs = cloudSends.Where(row=>CloudSendPresentation.ShowLocalInput(row,thread.ThreadId,
                cached.Concat(bookmarkMessages))).Select(row=>
            {
                var id=CloudSendPresentation.LocalInputId(row.RequestId);
                var message=new ChatMessage(long.MaxValue,id,"user",row.LocalInputText!,
                    null,row.CreatedAt!.Value)
                {
                    Thread=new ThreadMembership(thread.ThreadId,long.MaxValue),
                    ThreadTitle=Title(thread)
                };
                return new HistoryRow(id,message,thread.ThreadId,Title(thread),null)
                {
                    CloudThread=thread,LocalCloudSubmission=true,LocalCloudStopReason=row.StopReason
                };
            });
            return rows.Concat(localInputs).OrderBy(row=>row.Message!.CreatedAt)
                .ThenBy(row=>row.Message!.Sequence).ThenBy(row=>row.Id,StringComparer.Ordinal).ToArray();
        }
        if (openedThread is not null)
            return threads.TryGetValue(openedThread, out var bound)
                ? Rows(bound) : Project(source, unread, chronological, openedThread);

        var local = Project(source, unread, chronological, null, bookmarks: bookmarks);
        var byId = source.ToDictionary(m => m.Id, StringComparer.Ordinal);
        if (chronological)
        {
            // Only the pages that are actually loaded can enter chronological
            // display. Metadata rows are never counted as messages.
            return local.Concat(catalog.SelectMany(thread => Rows(thread)))
                .OrderBy(r => r.Message!.CreatedAt)
                .ThenBy(r => r.Message!.Sequence)
                .ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
        }

        var localLatest = source.Where(m => m.Thread is not null)
            .GroupBy(m => m.Thread!.ThreadId)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.CreatedAt).ThenBy(m => m.Sequence).Last());
        var blocks = new List<(DateTimeOffset? Time, long Tie, string Id, HistoryRow[] Rows)>();
        for (var i = 0; i < local.Length;)
        {
            var row = local[i++];
            if (row.IsSummary && row.ThreadId is { } id)
            {
                var block = new List<HistoryRow> { row };
                while (i < local.Length && !local[i].IsSummary && local[i].ThreadId == id)
                    block.Add(local[i++]);
                var latest = localLatest[id];
                blocks.Add((latest.CreatedAt, latest.Sequence, row.Id, block.ToArray()));
            }
            else
            {
                var message = byId[row.Id];
                blocks.Add((message.CreatedAt, message.Sequence, row.Id, [row]));
            }
        }
        foreach (var thread in catalog)
        {
            var cloudRows = Rows(thread);
            var newestRow = cloudRows.LastOrDefault();
            var newest = newestRow?.Message;
            var time = thread.Metadata.LatestMessageAt;
            if (newest is not null && (!time.HasValue || newest.CreatedAt > time.Value))
                time = newest.CreatedAt;
            // Missing actual message times used to push every unopened remote
            // conversation before all local rows. Use the provider revision as
            // a provisional list key only, never as an actual message time,
            // unread watermark, or a fabricated message.
            var provisional = !time.HasValue;
            var summary = new HistoryRow("thread:" + thread.ThreadId, null, thread.ThreadId,
                Title(thread), newest is not null && newest.CreatedAt == time && newestRow?.CloudBodyUnavailable == false
                    ? Excerpt(newest.Text) : thread.Metadata.LatestExcerpt ?? "")
            {
                CloudThread = thread,
                LatestMessageAt = time,
                CloudSortTimeProvisional = provisional,
                CloudUnreadOutsideRangeCount = outside.FirstOrDefault(item => item.ThreadId == thread.ThreadId)?.Count ?? 0
            };
            var block = new List<HistoryRow> { summary };
            block.AddRange(Rows(thread, includeBookmarks: true).Where(r => unread.Contains(r.Id) || r.Bookmarkable && bookmarks?.Contains(r.Id) == true));
            blocks.Add((time ?? thread.Metadata.SourceUpdatedAt, long.MaxValue, summary.Id, block.ToArray()));
        }
        return blocks.OrderBy(b => b.Time).ThenBy(b => b.Tie).ThenBy(b => b.Id, StringComparer.Ordinal)
            .SelectMany(b => b.Rows).ToArray();
    }

    public static HistoryRow[] Bookmarked(IReadOnlyList<ChatMessage> source, IReadOnlySet<string> bookmarks,
        IReadOnlyList<CloudConversationThread> catalog, IReadOnlyList<CloudCachedMessage> history,
        IReadOnlyList<CloudCachedMessage> additional)
    {
        return Project(source, new HashSet<string>(StringComparer.Ordinal), true, null, catalog,
            additional.Concat(history).DistinctBy(m => m.MessageId, StringComparer.Ordinal).ToArray())
            .Where(row => !row.IsSummary && row.Bookmarkable && bookmarks.Contains(row.Id))
            .Select(row => row.CloudEntry is { } entry && !history.Any(item => item.MessageId == row.Id && item.Entry == entry)
                ? row with { CloudBookmarkCacheOnly = true } : row).ToArray();
    }

    private static string Excerpt(string text)
    {
        var line = text.Trim().Split(['\r', '\n', '\u2028', '\u2029'], 2)[0].Trim();
        var info = new System.Globalization.StringInfo(line);
        return info.LengthInTextElements > 64 ? info.SubstringByTextElements(0, 64) + "…" : line;
    }
}

// Use the existing history date/time format. A summary older than the
// current local year includes its year; its tooltip always includes the year.
// The caller supplies the local year so formatting is independent of message
// ordering, clock-driven mutations, or synchronization.
internal static class HistoryTimestampText
{
    public static string Message(DateTimeOffset time) => time.LocalDateTime.ToString("M/d HH:mm");

    public static string Summary(DateTimeOffset time, int localYear) =>
        time.LocalDateTime.Year == localYear ? Message(time) : time.LocalDateTime.ToString("yyyy/M/d HH:mm");

    public static string Full(DateTimeOffset time) => time.LocalDateTime.ToString("yyyy/M/d HH:mm:ss");
}

// Layout supplies only the final visible candidate. Selecting a destination
// swaps its buffered draft; passive movement cannot redirect a nonempty one.
internal sealed class ConversationDrafts
{
    private readonly Dictionary<string, string> _buffers = new(StringComparer.Ordinal);
    public bool ReplyEnabled { get; private set; }
    public string? Candidate { get; private set; }
    public string? Target { get; private set; }
    public string Text => _buffers.GetValueOrDefault(Target ?? "") ?? "";
    public string? LabelTarget => ReplyEnabled ? Target ?? Candidate : Candidate;

    public void Write(string text)
    {
        var key = Target ?? "";
        if (text.Length == 0)
        {
            _buffers.Remove(key);
        }
        else _buffers[key] = text;
    }

    public void Restore(HagoromoChan.Contracts.ThreadDestination destination, string text, bool select = true)
    {
        var key = destination.StartNew ? "" : destination.ThreadId ?? "";
        if (select)
        {
            Target = key.Length == 0 ? null : key;
            Candidate = Target;
            ReplyEnabled = Target is not null;
        }
        if (text.Length == 0) _buffers.Remove(key);
        else _buffers[key] = text;
    }

    public bool ClearAccepted(HagoromoChan.Contracts.ThreadDestination destination, string sentText)
    {
        var key = destination.StartNew ? "" : destination.ThreadId ?? "";
        return _buffers.TryGetValue(key, out var current) && current == sentText && _buffers.Remove(key);
    }

    public void Observe(string? candidate, bool explicitOpen = false)
    {
        Candidate = candidate;
        if (explicitOpen && candidate is not null)
        {
            ReplyEnabled = true;
            Target = candidate;
        }
    }

    public void ReleaseEmptyReply(bool hasAttachments = false)
    {
        if (ReplyEnabled && Text.Length == 0 && !hasAttachments) Toggle();
    }

    public void Toggle()
    {
        if (ReplyEnabled)
        {
            ReplyEnabled = false;
            Target = null;
            return;
        }
        if (Candidate is null) return;
        ReplyEnabled = true;
        Target = Candidate;
    }

    public HagoromoChan.Contracts.ThreadDestination Destination =>
        Target is null ? new(true, null) : new(false, Target);
}

// Only opaque local IDs and deliberate-operation generation are retained
// while the external projection is hidden. These are not authorization.
internal sealed record CloudViewRecovery(Guid Session, string Provider, string Scope, long Intent,
    string? OpenedThread, string? DraftThread, string? Anchor, string? ReturnAnchor,
    string? PinnedAnchor, string? ExpandedCard, bool Chronological, string? DetailEnd = null)
{
    public bool Matches(Guid session, string? provider, string? scope, long intent) =>
        Session == session && Provider == provider && Scope == scope && Intent == intent;
}
