using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Implemented by a separately authenticated read adapter. Never construct
// one from a UI-supplied account ID, the Dot subscription, or an MCP reply.
public interface IAuthorizedCloudReader : ICloudConversationCatalogReader
{
    // A recent update-window check is not an exhaustive account scan.
    Task<CloudConversationCatalogPage> ReadRecentPageAsync(string? cursor, CancellationToken cancellationToken) =>
        ReadPageAsync(cursor, cancellationToken);
    Task<CloudReaderHistoryPage> ReadHistoryAsync(CloudConversationIdentity identity,
        string? beforeCursor, CancellationToken cancellationToken);
}

public sealed record CloudReaderHistoryPage(CloudConversationIdentity Identity,
    string? RequestedCursor, CloudHistoryEntry[] Entries, string? NextOlderCursor);

// Composition boundary, not a credential validator. Only the trusted host
// that has verified the reader's principal may attach it. A new/revoked
// session has no access to the previous session's projection, even for
// the same opaque account ID. All provider calls are outside the lock;
// storage and view publication are guarded by the current session identity.
public sealed class CloudReadSession(ChatStore store)
{
    private readonly object gate = new();
    private Active? active;
    private sealed class Active(IAuthorizedCloudReader reader)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public long Revision { get; set; } = 1;
        public IAuthorizedCloudReader Reader { get; } = reader;
        public string Provider { get; } = reader.Provider;
        public string Scope { get; } = reader.AccountScope;
        public Dictionary<string, CloudConversationThread> Observed { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HistoryWindow> Windows { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> PendingChanges { get; } = new(StringComparer.Ordinal);
        public bool CatalogRunning { get; set; }
        public bool CatalogComplete { get; set; }
        public string? CatalogNotice { get; set; }
        public string? RecentScanState { get; set; }
    }

    private sealed class HistoryWindow
    {
        public bool Loading { get; set; }
        public bool Initialized { get; set; }
        public string? Cursor { get; set; }
        public string? Notice { get; set; }
        public Dictionary<string, CloudCachedMessage> Visible { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OlderCursors { get; } = new(StringComparer.Ordinal);
    }

    public Guid AttachAuthorizedReader(IAuthorizedCloudReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (gate)
        {
            // Validate the scope before replacing the old authenticated view.
            var next = new Active(reader);
            _ = store.ListCloudConversations(next.Provider, next.Scope);
            active = next;
            return next.Id;
        }
    }

    public void Detach(Guid session)
    {
        lock (gate)
            if (active?.Id == session) active = null;
    }

    public CloudReadView View() => ViewIfChanged(null, null)!;

    public CloudReadView? ViewIfChanged(Guid? knownSession, long? knownRevision)
    {
        lock (gate)
        {
            if (active is not { } s)
                return new(null, null, null, false, false, null, [], [], []);
            if (knownSession == s.Id && knownRevision == s.Revision) return null;
            return new(s.Id, s.Provider, s.Scope, s.CatalogRunning, s.CatalogComplete, s.CatalogNotice,
                s.Observed.Values.OrderBy(t => t.ThreadId, StringComparer.Ordinal).ToArray(),
                s.Windows.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .SelectMany(p => Ordered(p.Value.Visible.Values)).ToArray(),
                s.Windows.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new CloudThreadHistoryState(p.Key, p.Value.Loading,
                        !p.Value.Initialized || p.Value.Cursor is not null, p.Value.Notice,
                        p.Value.Initialized)).ToArray(),
                s.Windows.Keys.SelectMany(id => store.ReadCloudUnread(s.Observed[id].Metadata.Identity))
                    .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                s.Revision, s.PendingChanges.Count, s.RecentScanState);
        }
    }

    public async Task EnumerateAsync(Guid session, CancellationToken cancellationToken)
    {
        Active s;
        lock (gate)
        {
            s = RequireActive(session);
            if (s.CatalogRunning) return;
            s.CatalogRunning = true;
            s.CatalogComplete = false;
            s.CatalogNotice = null;
            s.Revision++;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        try
        {
            for (var i = 0; i < 10_000; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await s.Reader.ReadPageAsync(cursor, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (active != s) return;
                    if (page is null || page.Conversations is null || page.Conversations.Length > 100 ||
                        !ValidCursor(page.NextCursor) ||
                        (page.NextCursor is { } next && !cursors.Add(next)) ||
                        page.Conversations.Any(m => m?.Identity is not { } id ||
                            id.Provider != s.Provider || id.AccountScope != s.Scope))
                        throw new ValidationException("Invalid scoped catalog response.");
                    foreach (var item in page.Conversations)
                    {
                        var saved = ObserveCatalogItem(s, item);
                        seen.Add(saved.ThreadId);
                    }
                    s.Revision++;
                    cursor = page.NextCursor;
                    if (cursor is null)
                    {
                        // An exhausted authorized catalog defines the currently
                        // visible set, not a deletion from the persistent cache.
                        foreach (var id in s.Observed.Keys.Where(id => !seen.Contains(id)).ToArray())
                        {
                            s.Observed.Remove(id);
                            s.Windows.Remove(id);
                            s.PendingChanges.Remove(id);
                        }
                        s.CatalogComplete = true;
                        return;
                    }
                }
            }
            throw new ValidationException("Catalog page budget exhausted.");
        }
        catch (UnauthorizedAccessException) { Detach(session); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate) if (active == s) s.CatalogNotice = "一覧同期を中断しました。";
            throw;
        }
        catch (Exception error) when (error is ValidationException or ConflictException or IOException or TimeoutException or HttpRequestException)
        {
            lock (gate) if (active == s) s.CatalogNotice = "一覧同期が完了していません。再取得できます。";
        }
        finally { lock (gate) if (active == s) { s.CatalogRunning = false; s.Revision++; } }
    }

    private CloudConversationThread ObserveCatalogItem(Active s, CloudConversationMetadata item)
    {
        var saved = store.UpsertCloudConversation(CloudConversationCatalogSync.NormalizeOptionalMetadata(item),
            queueRefreshOnChange: true);
        s.Observed[saved.ThreadId] = saved;
        store.EnsureCloudObservation(saved.Metadata.Identity);
        if (store.ReadCloudRefreshCandidate(saved.Metadata.Identity) is { } revision)
            s.PendingChanges[saved.ThreadId] = revision;
        if (!s.Windows.ContainsKey(saved.ThreadId) &&
            store.ReadCloudUnread(saved.Metadata.Identity).Length > 0)
            s.Windows.Add(saved.ThreadId, CreatePreview(saved.Metadata.Identity));
        return saved;
    }

    // The provider's recent update-order view is a bounded overlapping
    // observation, not a proof that every change in the account was seen.
    // Keep omitted conversations and durable unresolved history candidates.
    public async Task RefreshRecentAsync(Guid session, CancellationToken cancellationToken)
    {
        const int maxPages = 3;
        Active s;
        lock (gate)
        {
            s = RequireActive(session);
            if (!s.CatalogComplete || s.CatalogRunning) return;
            s.CatalogRunning = true;
            s.CatalogNotice = "最近の会話更新を確認中";
            s.RecentScanState = "running";
            s.Revision++;
        }
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var i = 0; i < maxPages; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await s.Reader.ReadRecentPageAsync(cursor, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (active != s) return;
                    if (page is null || page.Conversations is null || page.Conversations.Length > 100 ||
                        !ValidCursor(page.NextCursor) ||
                        (page.NextCursor is { } next && !seenCursors.Add(next)) ||
                        page.Conversations.Any(m => m?.Identity is not { } id ||
                            id.Provider != s.Provider || id.AccountScope != s.Scope))
                        throw new ValidationException("Invalid recent catalog response.");
                    foreach (var item in page.Conversations) ObserveCatalogItem(s, item);
                    cursor = page.NextCursor;
                    s.Revision++;
                    if (cursor is null) break;
                }
            }
            lock (gate) if (active == s)
            {
                s.RecentScanState = cursor is null ? "window_checked" : "bounded";
                s.CatalogNotice = cursor is null ? "最近の会話更新を確認（発言差分は別途確認）" :
                    "最近の会話更新の一部を確認（全体の更新範囲は未確定）";
            }
        }
        catch (UnauthorizedAccessException) { Detach(session); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate) if (active == s) { s.RecentScanState = "failed"; s.CatalogNotice = "最近の会話更新確認を中断しました。"; }
            throw;
        }
        catch (Exception error) when (error is ValidationException or ConflictException or IOException or TimeoutException or HttpRequestException)
        {
            lock (gate) if (active == s) { s.RecentScanState = "failed"; s.CatalogNotice = "最近の会話更新を確認できません。再確認します。"; }
        }
        finally { lock (gate) if (active == s) { s.CatalogRunning = false; s.Revision++; } }
    }

    public async Task RequestHistoryAsync(Guid session, string threadId, string? beforeMessageId,
        CancellationToken cancellationToken)
    {
        Active s;
        CloudConversationThread thread;
        HistoryWindow window;
        string? cursor;
        lock (gate)
        {
            s = RequireActive(session);
            if (!s.Observed.TryGetValue(threadId, out thread!)) throw new KeyNotFoundException();
            if (!s.Windows.TryGetValue(threadId, out window!))
            {
                if (beforeMessageId is not null) throw new KeyNotFoundException();
                window = CreatePreview(thread.Metadata.Identity);
                s.Windows.Add(threadId, window);
            }
            if (window.Loading) return;
            var oldest = Ordered(window.Visible.Values).FirstOrDefault();
            if (beforeMessageId is not null && oldest?.MessageId != beforeMessageId)
                throw new ValidationException("History request is not anchored to the visible oldest message.");
            if (beforeMessageId is not null && window.Initialized && window.Cursor is null) return;
            cursor = beforeMessageId is not null && window.Initialized ? window.Cursor : null;
            window.Loading = true;
            window.Notice = !window.Initialized && window.Visible.Count > 0
                ? "保存済み履歴（現在の連続範囲は未確認）" : null;
            s.Revision++;
        }
        var latest = cursor is null;
        try
        {
            // A short or empty page may have a continuation. Follow empty
            // pages automatically so the user need not scroll a nonexistent row.
            var visited = new HashSet<string>(StringComparer.Ordinal);
            if (cursor is not null) visited.Add(cursor);
            for (var i = 0; i < 100; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await s.Reader.ReadHistoryAsync(thread.Metadata.Identity, cursor, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (active != s || !s.Windows.TryGetValue(threadId, out var current) || current != window) return;
                    if (page is null || page.Identity != thread.Metadata.Identity ||
                        page.RequestedCursor != cursor || page.Entries is null || page.Entries.Length > 100 ||
                        page.Entries.Any(e => e is null) ||
                        !ValidCursor(page.NextOlderCursor) ||
                        (page.NextOlderCursor is { } next && (!visited.Add(next) ||
                         !latest && window.OlderCursors.Contains(next))))
                        throw new ValidationException("Invalid scoped history response.");
                    // Empty continuation pages locate the next actual range.
                    // Do not publish a new boundary or discard the old one
                    // until a nonempty page or explicit terminal is received.
                    if (page.Entries.Length == 0 && page.NextOlderCursor is { } emptyNext)
                    {
                        cursor = emptyNext;
                        continue;
                    }
                    if (!latest && Ordered(window.Visible.Values).FirstOrDefault() is { } oldest)
                    {
                        var known = window.Visible.Values.Select(m => m.Entry.SourceMessageId)
                            .ToHashSet(StringComparer.Ordinal);
                        if (page.Entries.Any(e => e is not null && !known.Contains(e.SourceMessageId) &&
                            CompareHistoryOrder(e, oldest.Entry) >= 0))
                            throw new ValidationException("Older page crosses the verified history boundary.");
                    }
                    // Validate all entries and apply atomically in the store.
                    store.ApplyObservedCloudHistory(thread.Metadata.Identity, page.Entries, latest, page.NextOlderCursor);
                    var verified = store.ReadCloudHistoryEntries(thread.Metadata.Identity,
                        page.Entries.Select(e => e.SourceMessageId).ToArray());
                    // Never concatenate a saved preview (or a disjoint older
                    // refresh) with a new current page. Only the provider's
                    // successive pages establish the visible continuous range.
                    // Persisted historical IDs remain available for deduplication.
                    if (latest)
                    {
                        window.Visible.Clear();
                        window.OlderCursors.Clear();
                    }
                    Merge(window, verified);
                    s.Observed[threadId] = store.ListCloudConversations(s.Provider, s.Scope)
                        .Single(t => t.ThreadId == threadId);
                    foreach (var visitedCursor in visited) window.OlderCursors.Add(visitedCursor);
                    window.Cursor = page.NextOlderCursor;
                    window.Initialized = true;
                    window.Notice = null;
                    return;
                }
            }
            throw new ValidationException("History page budget exhausted.");
        }
        catch (UnauthorizedAccessException) { Detach(session); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate) if (active == s) window.Notice = NoticeFor(window, "履歴同期を中断しました。");
            throw;
        }
        catch (Exception error) when (error is ValidationException or ConflictException or IOException or TimeoutException or HttpRequestException)
        {
            lock (gate) if (active == s) window.Notice = NoticeFor(window, "履歴の取得範囲を確定できません。再取得できます。");
        }
        finally { lock (gate) if (active == s) { window.Loading = false; s.Revision++; } }
    }

    private HistoryWindow CreatePreview(CloudConversationIdentity identity)
    {
        var window = new HistoryWindow();
        var saved = store.ReadCloudSavedRange(identity);
        // Persisted former cursor/terminal are evidence, not authority in the
        // current session. Deliberately re-establish it from the latest page.
        Merge(window, saved?.Messages ?? store.ReadCloudHistory(identity).Messages);
        if (window.Visible.Count > 0) window.Notice = "保存済み履歴（現在の連続範囲は未確認）";
        return window;
    }

    public void MarkRead(Guid session, IReadOnlyList<string> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count > 1000 || messages.Any(string.IsNullOrWhiteSpace))
            throw new ValidationException("Invalid cloud read IDs.");
        lock (gate)
        {
            var s = RequireActive(session);
            var requested = messages.ToHashSet(StringComparer.Ordinal);
            // Only a currently observed identity and displayed message ID
            // can be changed by the local read gesture. Dot is never touched.
            var changed = false;
            foreach (var (thread, window) in s.Windows)
            {
                var identity = s.Observed[thread].Metadata.Identity;
                var visible = store.ReadCloudUnread(identity).Where(id =>
                    window.Visible.ContainsKey(id) && requested.Contains(id)).ToArray();
                if (visible.Length > 0)
                {
                    store.MarkCloudRead(identity, visible);
                    changed = true;
                }
            }
            if (changed) s.Revision++;
        }
    }

    private Active RequireActive(Guid session) => active is { } s && s.Id == session
        ? s : throw new UnauthorizedAccessException("Cloud read session is no longer authorized.");

    private static string NoticeFor(HistoryWindow window, string notice) =>
        !window.Initialized && window.Visible.Count > 0 ? "保存済み履歴（現在の連続範囲は未確認）。" + notice : notice;

    private static int CompareHistoryOrder(CloudHistoryEntry left, CloudHistoryEntry right)
    {
        var time = left.CreatedAt.CompareTo(right.CreatedAt);
        if (time != 0) return time;
        var order = (left.SourceOrder ?? -1).CompareTo(right.SourceOrder ?? -1);
        return order != 0 ? order : StringComparer.Ordinal.Compare(left.SourceMessageId, right.SourceMessageId);
    }

    private static bool ValidCursor(string? cursor) => cursor is null || cursor.Length is >= 1 and <= 8192;
    private static IEnumerable<CloudCachedMessage> Ordered(IEnumerable<CloudCachedMessage> entries) =>
        entries.OrderBy(m => m.Entry.CreatedAt).ThenBy(m => m.Entry.SourceOrder ?? -1)
            .ThenBy(m => m.Entry.SourceMessageId, StringComparer.Ordinal);

    private static void Merge(HistoryWindow window, IEnumerable<CloudCachedMessage> messages)
    {
        foreach (var message in messages) window.Visible[message.MessageId] = message;
    }
}
