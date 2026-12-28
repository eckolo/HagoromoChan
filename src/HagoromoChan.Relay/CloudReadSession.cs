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
    string? RequestedCursor, CloudHistoryEntry[] Entries, string? NextOlderCursor, bool MayHaveGaps = false);

// Composition boundary, not a credential validator. Only the trusted host
// that has verified the reader's principal may attach it. A new session
// has no authority over old bodies or unread state; only a verified restored
// registration can show its previous catalog membership as provisional metadata.
// All provider calls are outside the lock;
// storage and view publication are guarded by the current session identity.
public sealed class CloudReadSession(ChatStore store)
{
    private readonly object gate = new();
    private Active? active;
    private sealed class Active(IAuthorizedCloudReader reader, CloudCatalogRegistration? catalogRegistration)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public long Revision { get; set; } = 1;
        public IAuthorizedCloudReader Reader { get; } = reader;
        public string Provider { get; } = reader.Provider;
        public string Scope { get; } = reader.AccountScope;
        public CloudCatalogRegistration? CatalogRegistration { get; } = catalogRegistration;
        public Dictionary<string, CloudConversationThread> Cached { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, CloudConversationThread> Observed { get; } = new(StringComparer.Ordinal);
        public HashSet<string> BookmarkSelection { get; } = new(StringComparer.Ordinal);
        public HashSet<string> BookmarkOffered { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HistoryWindow> Windows { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> PendingChanges { get; } = new(StringComparer.Ordinal);
        public CatalogProgress? CatalogProgress { get; set; }
        public bool CatalogRunning { get; set; }
        public bool CatalogComplete { get; set; }
        public bool CatalogReadFailed { get; set; }
        public string? CatalogNotice { get; set; }
        public string? RecentScanState { get; set; }
        public long RefreshSequence { get; set; }
        public Dictionary<string, long> LastRefreshAttempt { get; } = new(StringComparer.Ordinal);
    }

    private sealed class CatalogProgress
    {
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Cursors { get; } = new(StringComparer.Ordinal);
        public string? Cursor { get; set; }
        public int Pages { get; set; }
        public int ConsecutiveFailures { get; set; }
    }

    private sealed class HistoryWindow
    {
        public bool Loading { get; set; }
        public bool ReadFailed { get; set; }
        public bool Initialized { get; set; }
        public bool MayHaveGaps { get; set; }
        // A tentative cursor is safe for further reading but does not attest
        // continuity. Boundary comes from the provider path, not cached rows.
        public bool CursorVerified { get; set; }
        public CloudHistoryEntry? CursorBoundary { get; set; }
        public string? Cursor { get; set; }
        public string? Notice { get; set; }
        public Dictionary<string, CloudCachedMessage> Visible { get; } = new(StringComparer.Ordinal);
        public HashSet<string> VerifiedVisibleIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OlderCursors { get; } = new(StringComparer.Ordinal);
        public Catchup? PendingCatchup { get; set; }
    }

    private sealed class Catchup(ChatStore.Observation baseline, DateTimeOffset revision)
    {
        public ChatStore.Observation Baseline { get; } = baseline;
        public DateTimeOffset Revision { get; } = revision;
        public Dictionary<string, CloudHistoryEntry> Entries { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Cursors { get; } = new(StringComparer.Ordinal);
        public string? Cursor { get; set; }
        public int PageCount { get; set; }
        public long Characters { get; set; }
        public int ConsecutiveFailures { get; set; }
        public bool MayHaveGaps { get; set; }
    }

    public Guid AttachAuthorizedReader(IAuthorizedCloudReader reader) => AttachAuthorizedReader(reader, null, false);

    // Only the gateway can restore a verified, unchanged persisted subscription.
    // A provisional metadata row is not authority to retrieve or reveal history.
    internal Guid AttachAuthorizedReader(IAuthorizedCloudReader reader, CloudCatalogRegistration? catalogRegistration, bool restoreCatalog)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (gate)
        {
            // Validate the scope before replacing the old authenticated view.
            var next = new Active(reader, catalogRegistration);
            var cached = store.ListCloudConversations(next.Provider, next.Scope);
            if (restoreCatalog && catalogRegistration is not null)
            {
                var membership = store.ReadCloudCatalogMembership(catalogRegistration);
                foreach (var thread in cached.Where(t => membership.Contains(t.ThreadId)))
                    next.Cached.Add(thread.ThreadId, thread with
                    {
                        Metadata = thread.Metadata with { LatestExcerpt = null }
                    });
                if (next.Cached.Count > 0) next.CatalogNotice = "保存済み一覧を表示・再確認待ち";
            }
            active = next;
            return next.Id;
        }
    }

    public void Detach(Guid session)
    {
        lock (gate)
            if (active?.Id == session) active = null;
    }

    // A sender may use only a freshly observed binding of the current reader.
    // This is identity evidence; it grants no permission to send.
    internal Guid? CurrentObservedSessionId()
    {
        lock (gate) return active?.Id;
    }

    internal CloudSendTarget? TryResolveCloudSendTarget(Guid session, string threadId)
    {
        lock (gate)
            return active is { } s && s.Id == session && s.Observed.TryGetValue(threadId, out var t)
                ? new CloudSendTarget(t.ThreadId, t.Metadata.Identity, t.Metadata.Kind) : null;
    }

    internal DateTimeOffset? ObservedCloudSendRevision(Guid session,string threadId)
    {
        lock(gate)
            return active is { } s && s.Id==session && s.Observed.TryGetValue(threadId,out var thread)
                ? thread.Metadata.SourceUpdatedAt:null;
    }

    internal T UseObservedCloudDotOriginTarget<T>(string scope,string conversationId,string kind,Func<CloudSendTarget,T> action)
    {
        lock(gate)
        {
            if(active is not { } s || s.Scope!=scope || s.Provider!="chatgpt")
                throw new UnauthorizedAccessException("Cloud origin account is not current.");
            var candidates=s.Observed.Values.Where(t=>t.Metadata.Identity.ConversationId==conversationId &&
                t.Metadata.Kind==kind).ToArray();
            if(candidates.Length!=1)throw new UnauthorizedAccessException("Cloud origin target is not observed.");
            var match=candidates[0];
            return action(new(match.ThreadId,match.Metadata.Identity,match.Metadata.Kind));
        }
    }

    internal T UseObservedCloudSendTargets<T>(Guid session,string scope,Func<IReadOnlySet<CloudSendTarget>,T> action)
    {
        lock(gate)
        {
            if(active is not { } s || s.Id!=session || s.Scope!=scope || s.Provider!="chatgpt")
                throw new UnauthorizedAccessException("Cloud send scope is not current.");
            var observed=s.Observed.Values.Select(t=>new CloudSendTarget(t.ThreadId,t.Metadata.Identity,t.Metadata.Kind))
                .ToHashSet();
            return action(observed);
        }
    }

    internal T UseObservedCloudSendTarget<T>(Guid session, string threadId, Func<CloudSendTarget,T> action)
    {
        lock (gate)
        {
            var target = TryResolveCloudSendTarget(session, threadId) ??
                throw new UnauthorizedAccessException("Cloud send destination not current.");
            return action(target);
        }
    }

    public CloudReadView View() => ViewIfChanged(null, null)!;

    public CloudReadView? ViewIfChanged(Guid? knownSession, long? knownRevision,
        IReadOnlyList<string>? bookmarkIds = null)
    {
        // The view endpoint is local-only and only accepts bounded cached IDs.
        // No ID is interpreted as an account, cursor or provider message ID.
        if (bookmarkIds is not null && (bookmarkIds.Count > 10000 || bookmarkIds.Any(id =>
            id is null || !id.StartsWith("cloud_", StringComparison.Ordinal) ||
            !Guid.TryParseExact(id[6..], "N", out var value) || value == Guid.Empty)))
            throw new ValidationException("Invalid cached bookmark IDs.");
        lock (gate)
        {
            if (active is not { } s)
                return new(null, null, null, false, false, null, [], [], []);
            var selectionChanged = bookmarkIds is not null && !s.BookmarkSelection.SetEquals(bookmarkIds);
            if (knownSession == s.Id && knownRevision == s.Revision && !selectionChanged) return null;
            var unread = new List<string>();
            var outside = new List<CloudUnreadOutsideRange>();
            foreach (var (thread, window) in s.Windows)
            {
                var positions = store.ReadCloudUnreadPositions(s.Observed[thread].Metadata.Identity);
                unread.AddRange(positions.Select(item => item.MessageId));
                var hidden = positions.Where(item => !window.Visible.ContainsKey(item.MessageId)).ToArray();
                if (hidden.Length > 0)
                    outside.Add(new(thread, hidden.Length, hidden[0].MessageId, hidden[0].CreatedAt));
            }
            CloudCachedMessage[]? bookmarks = null;
            string[]? bookmarkUnread = null;
            if (bookmarkIds is not null)
            {
                var selection = bookmarkIds.ToHashSet(StringComparer.Ordinal);
                bookmarks = store.ReadCloudBookmarks(s.Provider, s.Scope,
                    s.Observed.Keys.ToHashSet(StringComparer.Ordinal), selection);
                s.BookmarkSelection.Clear();
                s.BookmarkSelection.UnionWith(selection);
                // Existing unread observations only. An unopened cache row
                // does not independently create a new-arrival count.
                bookmarkUnread = bookmarks.Where(item => item.Entry.HasCompleteFinalAnswer && unread.Contains(item.MessageId))
                    .Select(item => item.MessageId).ToArray();
                s.BookmarkOffered.Clear();
                s.BookmarkOffered.UnionWith(bookmarkUnread);
            }
            return new(s.Id, s.Provider, s.Scope, s.CatalogRunning, s.CatalogComplete, s.CatalogNotice,
                s.Observed.Values.Concat(s.Cached.Values).OrderBy(t => t.ThreadId, StringComparer.Ordinal).ToArray(),
                s.Windows.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .SelectMany(p => Ordered(p.Value.Visible.Values)).ToArray(),
                s.Windows.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new CloudThreadHistoryState(p.Key, p.Value.Loading,
                        !p.Value.Initialized || p.Value.Cursor is not null, p.Value.Notice,
                        p.Value.Initialized && !p.Value.MayHaveGaps, p.Value.ReadFailed, false,
                        p.Value.MayHaveGaps))
                    .Concat(s.Cached.Keys.OrderBy(id => id, StringComparer.Ordinal)
                        .Select(id => new CloudThreadHistoryState(id, false, false, "一覧の再確認待ち", false, false, true))).ToArray(),
                unread.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                s.Revision, s.PendingChanges.Count, s.RecentScanState,
                outside.OrderBy(item => item.ThreadId, StringComparer.Ordinal).ToArray(), s.CatalogReadFailed,
                bookmarks, bookmarkUnread);
        }
    }

    public async Task EnumerateAsync(Guid session, CancellationToken cancellationToken)
    {
        const int pagesPerPass = 8;
        Active s;
        CatalogProgress scan;
        lock (gate)
        {
            s = RequireActive(session);
            if (s.CatalogRunning) return;
            scan = s.CatalogProgress ??= new();
            s.CatalogRunning = true;
            s.CatalogReadFailed = false;
            s.CatalogComplete = false;
            s.RecentScanState = null;
            s.CatalogNotice = scan.Pages == 0 ? null : "前回の一覧取得位置から再開中";
            s.Revision++;
        }
        try
        {
            for (var i = 0; i < pagesPerPass; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await s.Reader.ReadPageAsync(scan.Cursor, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (active != s || s.CatalogProgress != scan) return;
                    if (page is null || page.Conversations is null || page.Conversations.Length > 100 ||
                        page.RequiresFullRescan || !ValidCursor(page.NextCursor) ||
                        (page.NextCursor is { } next && scan.Cursors.Contains(next)) ||
                        page.Conversations.Any(m => m?.Identity is not { } id ||
                            id.Provider != s.Provider || id.AccountScope != s.Scope))
                        throw new ValidationException("Invalid scoped catalog response.");
                    foreach (var item in page.Conversations)
                    {
                        var saved = ObserveCatalogItem(s, item);
                        scan.Seen.Add(saved.ThreadId);
                    }
                    s.Revision++;
                    scan.Pages++;
                    scan.ConsecutiveFailures = 0;
                    scan.Cursor = page.NextCursor;
                    if (scan.Cursor is null)
                    {
                        // An exhausted authorized catalog defines the currently
                        // visible set, not a deletion from the persistent cache.
                        foreach (var id in s.Observed.Keys.Where(id => !scan.Seen.Contains(id)).ToArray())
                        {
                            s.Observed.Remove(id);
                            s.Windows.Remove(id);
                            s.PendingChanges.Remove(id);
                            s.LastRefreshAttempt.Remove(id);
                        }
                        s.Cached.Clear();
                        PersistCatalog(s);
                        s.CatalogProgress = null;
                        s.CatalogComplete = true;
                        s.CatalogNotice = null;
                        return;
                    }
                    scan.Cursors.Add(scan.Cursor);
                    if (scan.Pages >= 10_000)
                        throw new ValidationException("Catalog page budget exhausted.");
                }
            }
            lock (gate) if (active == s && s.CatalogProgress == scan)
                s.CatalogNotice = "一覧取得を継続します（取得済み範囲を保持）";
        }
        catch (UnauthorizedAccessException) { Detach(session); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate) if (active == s) { s.CatalogReadFailed = true; s.CatalogNotice = "一覧同期を中断しました。"; }
            throw;
        }
        catch (Exception error) when (error is ValidationException or ConflictException or IOException or TimeoutException or HttpRequestException)
        {
            lock (gate) if (active == s && s.CatalogProgress == scan)
            {
                s.CatalogReadFailed = true;
                // Never discard confirmed visible rows on a temporary failure.
                // A corrupt/cyclic cursor or three failures at the same
                // boundary restart the walk, not the user's cached identity.
                if (error is ValidationException or ConflictException || ++scan.ConsecutiveFailures >= 3)
                    s.CatalogProgress = null;
                s.CatalogNotice = s.CatalogProgress is null
                    ? "一覧同期が完了していません。先頭から再確認します。"
                    : "一覧同期が完了していません。取得位置から再確認します。";
            }
        }
        catch (Exception)
        {
            // Unexpected execution failures must not be reported as a normal
            // continuation or cause an immediate, unbounded retry loop.
            lock (gate) if (active == s)
            {
                s.CatalogReadFailed = true;
                s.CatalogNotice = "一覧同期の処理が失敗しました。再確認します。";
            }
            throw;
        }
        finally { lock (gate) if (active == s) { s.CatalogRunning = false; s.Revision++; } }
    }

    private CloudConversationThread ObserveCatalogItem(Active s, CloudConversationMetadata item)
    {
        var saved = store.UpsertCloudConversation(CloudConversationCatalogSync.NormalizeOptionalMetadata(item),
            queueRefreshOnChange: true);
        s.Cached.Remove(saved.ThreadId);
        s.Observed[saved.ThreadId] = saved;
        // A project rename is independent of conversation updates, including
        // other observed threads outside this bounded recent page. Reload only
        // when the incoming project evidence can enrich an observed peer.
        if (item.ProjectId is { } project && item.ProjectNameUpdatedAt is { } projectRevision &&
            s.Observed.Values.Any(thread => thread.Metadata.ProjectId == project &&
                (!thread.Metadata.ProjectNameUpdatedAt.HasValue || thread.Metadata.ProjectNameUpdatedAt < projectRevision)))
            foreach (var thread in store.ListCloudConversations(s.Provider, s.Scope))
                if (thread.Metadata.ProjectId == project && s.Observed.ContainsKey(thread.ThreadId))
                    s.Observed[thread.ThreadId] = thread;
        store.EnsureCloudObservation(saved.Metadata.Identity);
        if (store.ReadCloudRefreshCandidate(saved.Metadata.Identity) is { } revision)
            s.PendingChanges[saved.ThreadId] = revision;
        else s.PendingChanges.Remove(saved.ThreadId);
        if (!s.Windows.ContainsKey(saved.ThreadId) &&
            (store.ReadCloudUnread(saved.Metadata.Identity).Length > 0 ||
             store.ReadCloudHistoryGap(saved.Metadata.Identity)))
            s.Windows.Add(saved.ThreadId, CreatePreview(saved.Metadata.Identity));
        return saved;
    }

    private void PersistCatalog(Active s)
    {
        if (s.CatalogRegistration is { } key)
            store.SaveCloudCatalogMembership(key, s.Observed.Keys);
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
            s.CatalogReadFailed = false;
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
                    s.Revision++;
                    if (page.RequiresFullRescan)
                    {
                        s.CatalogProgress = null;
                        s.CatalogComplete = false;
                        s.RecentScanState = "full_rescan_requested";
                        s.CatalogNotice = "一覧全体を再確認します（取得済み範囲を保持）";
                        return;
                    }
                    cursor = page.NextCursor;
                    if (cursor is null) break;
                }
            }
            lock (gate) if (active == s)
            {
                PersistCatalog(s);
                s.RecentScanState = cursor is null ? "window_checked" : "bounded";
                s.CatalogNotice = cursor is null ? "最近の会話更新を確認（発言差分は別途確認）" :
                    "最近の会話更新の一部を確認（全体の更新範囲は未確定）";
            }
        }
        catch (UnauthorizedAccessException) { Detach(session); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate) if (active == s) { s.CatalogReadFailed = true; s.RecentScanState = "failed"; s.CatalogNotice = "最近の会話更新確認を中断しました。"; }
            throw;
        }
        catch (Exception error) when (error is ValidationException or ConflictException or IOException or TimeoutException or HttpRequestException)
        {
            lock (gate) if (active == s) { s.CatalogReadFailed = true; s.RecentScanState = "failed"; s.CatalogNotice = "最近の会話更新を確認できません。再確認します。"; }
        }
        catch (Exception)
        {
            // Unexpected execution failures must not be reported as a normal
            // continuation or cause an immediate, unbounded retry loop.
            lock (gate) if (active == s)
            {
                s.CatalogReadFailed = true;
                s.CatalogNotice = "一覧同期の処理が失敗しました。再確認します。";
            }
            throw;
        }
        finally { lock (gate) if (active == s) { s.CatalogRunning = false; s.Revision++; } }
    }

    // Round-robin across pending observed identities. A slow or unavailable
    // conversation does not permanently monopolize the recent scan.
    public async Task RefreshPendingHistoryAsync(Guid session, CancellationToken cancellationToken)
    {
        string[] candidates;
        lock (gate)
        {
            if (active is not { } s || s.Id != session || !s.CatalogComplete) return;
            candidates = s.PendingChanges.Keys.Where(id => s.Observed.ContainsKey(id) &&
                    (!s.Windows.TryGetValue(id, out var w) || !w.Loading))
                .OrderBy(id => s.Windows.TryGetValue(id, out var window) && window.MayHaveGaps)
                .ThenBy(id => s.LastRefreshAttempt.GetValueOrDefault(id))
                .ThenBy(id => id, StringComparer.Ordinal).Take(2).ToArray();
            foreach (var id in candidates) s.LastRefreshAttempt[id] = ++s.RefreshSequence;
        }
        foreach (var id in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await RequestHistoryAsync(session, id, null, cancellationToken, pendingOnly: true); }
            catch (UnauthorizedAccessException) { return; }
            catch (KeyNotFoundException) { /* no longer observed */ }
        }
    }

    public async Task RequestHistoryAsync(Guid session, string threadId, string? beforeMessageId,
        CancellationToken cancellationToken, bool pendingOnly = false)
    {
        Active s;
        CloudConversationThread thread;
        HistoryWindow window;
        string? cursor;
        Catchup? catchup = null;
        lock (gate)
        {
            s = RequireActive(session);
            if (!s.Observed.TryGetValue(threadId, out thread!)) throw new KeyNotFoundException();
            if (pendingOnly && !s.PendingChanges.ContainsKey(threadId)) return;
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
            if (cursor is null)
            {
                // An explicit latest selection may discover a gap before the
                // next catalog scan. It too must use the fixed observation.
                var revision = store.ReadCloudRefreshCandidate(thread.Metadata.Identity)
                    ?? store.EnsureCloudRefreshCandidate(thread.Metadata.Identity);
                s.PendingChanges[threadId] = revision;
                var baseline = store.ReadCloudObservation(thread.Metadata.Identity);
                if (window.PendingCatchup is not { } staged || staged.Baseline != baseline)
                    window.PendingCatchup = new(baseline, revision);
                catchup = window.PendingCatchup;
            }
            window.Loading = true;
            window.ReadFailed = false;
            window.Notice = window.MayHaveGaps ? GapNotice :
                !window.Initialized && window.Visible.Count > 0
                ? "保存済み履歴（現在の連続範囲は未確認）" : null;
            s.Revision++;
        }
        try
        {
            if (catchup is not null)
            {
                await ReadCatchupAsync(s, thread, window, catchup, cancellationToken);
                return;
            }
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
                         window.OlderCursors.Contains(next))))
                        throw new ValidationException("Invalid scoped history response.");
                    // Empty continuation pages locate the next actual range.
                    // Do not publish a new boundary or discard the old one
                    // until a nonempty page or explicit terminal is received.
                    if (!page.MayHaveGaps && page.Entries.Length == 0 && page.NextOlderCursor is { } emptyNext)
                    {
                        cursor = emptyNext;
                        continue;
                    }
                    if (window.CursorBoundary is { } oldest)
                    {
                        var known = window.Visible.Values.Select(m => m.Entry.SourceMessageId)
                            .ToHashSet(StringComparer.Ordinal);
                        // The exact authenticated provider cursor proves page
                        // membership, not an ordering of opaque IDs at equal
                        // timestamps. Reject actual chronology contradictions;
                        // an unavailable order must not hide a known boundary
                        // order on another row at the same timestamp.
                        var oldestKnownOrder = window.Visible.Values
                            .Where(m => m.Entry.CreatedAt == oldest.CreatedAt)
                            .Select(m => m.Entry.SourceOrder).Min();
                        if (page.Entries.Any(e => !known.Contains(e.SourceMessageId) &&
                            (e.CreatedAt > oldest.CreatedAt ||
                             e.CreatedAt == oldest.CreatedAt &&
                             e.SourceOrder.HasValue && oldestKnownOrder.HasValue &&
                             e.SourceOrder.Value >= oldestKnownOrder.Value)))
                            throw new ValidationException("Older page crosses the verified history boundary.");
                    }
                    // Older history does not advance the actual latest
                    // observation or consume an outstanding refresh candidate.
                    var trustedContinuation = window.CursorVerified && !page.MayHaveGaps;
                    if (trustedContinuation)
                        store.ApplyObservedCloudHistory(thread.Metadata.Identity, page.Entries, false,
                            page.NextOlderCursor, clearGap: page.NextOlderCursor is null);
                    else
                        store.ApplyPartialCloudHistory(thread.Metadata.Identity, page.Entries);
                    var priorGap = window.MayHaveGaps;
                    window.CursorVerified = trustedContinuation;
                    window.MayHaveGaps = !trustedContinuation ||
                        (window.MayHaveGaps && page.NextOlderCursor is not null);
                    window.CursorBoundary = page.Entries.OrderBy(e => e.CreatedAt)
                        .ThenBy(e => e.SourceOrder ?? -1).FirstOrDefault() ?? window.CursorBoundary;
                    var verified = store.ReadCloudHistoryEntries(thread.Metadata.Identity,
                        page.Entries.Select(e => e.SourceMessageId).ToArray());
                    Merge(window, verified);
                    if (trustedContinuation)
                    {
                        foreach (var row in verified) window.VerifiedVisibleIds.Add(row.MessageId);
                        if (priorGap && !window.MayHaveGaps)
                            foreach (var id in window.Visible.Keys.Where(id => !window.VerifiedVisibleIds.Contains(id)).ToArray())
                                window.Visible.Remove(id);
                    }
                    else window.VerifiedVisibleIds.Clear();
                    s.Observed[threadId] = store.ListCloudConversations(s.Provider, s.Scope)
                        .Single(t => t.ThreadId == threadId);
                    foreach (var visitedCursor in visited) window.OlderCursors.Add(visitedCursor);
                    window.Cursor = page.NextOlderCursor;
                    window.Initialized = true;
                    window.Notice = window.MayHaveGaps ? GapNotice : null;
                    return;
                }
            }
            throw new ValidationException("History page budget exhausted.");
        }
        catch (UnauthorizedAccessException) { Detach(session); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate) if (active == s) { window.ReadFailed = true; window.Notice = NoticeFor(window, "履歴同期を中断しました。"); }
            throw;
        }
        catch (Exception error) when (error is ValidationException or ConflictException or IOException or TimeoutException or HttpRequestException)
        {
            lock (gate) if (active == s)
            {
                window.ReadFailed = true;
                // An unavailable cursor may be stale. Never spin forever
                // on one opaque cursor; leave the durable candidate intact.
                if (error is ValidationException or ConflictException ||
                    window.PendingCatchup is { } failed && ++failed.ConsecutiveFailures >= 3)
                    window.PendingCatchup = null;
                window.Notice = NoticeFor(window, "履歴の取得範囲を確定できません。再取得できます。");
            }
        }
        finally { lock (gate) if (active == s) { window.Loading = false; s.Revision++; } }
    }

    // Stage several exact provider pages without moving the saved waterline.
    // A bounded pass can resume only with this reader session; a restart
    // discards cursors and re-reads from the current latest page.
    private async Task ReadCatchupAsync(Active s, CloudConversationThread thread,
        HistoryWindow window, Catchup scan, CancellationToken cancellationToken)
    {
        const int pagesPerPass = 8;
        const int maxPages = 100;
        for (var i = 0; i < pagesPerPass; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cursor = scan.Cursor;
            var page = await s.Reader.ReadHistoryAsync(thread.Metadata.Identity, cursor, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (active != s || !s.Windows.TryGetValue(thread.ThreadId, out var current) || current != window ||
                    window.PendingCatchup != scan) return;
                if (page is null || page.Identity != thread.Metadata.Identity || page.RequestedCursor != cursor ||
                    page.Entries is null || page.Entries.Length > 100 || page.Entries.Any(e => e is null) ||
                    !ValidCursor(page.NextOlderCursor) ||
                    (page.NextOlderCursor is { } next && (next == cursor || scan.Cursors.Contains(next))))
                    throw new ValidationException("Invalid catch-up page.");
                var previousOldest = scan.Entries.Values.OrderBy(e => e.CreatedAt)
                    .ThenBy(e => e.SourceOrder ?? -1).FirstOrDefault();
                foreach (var e in page.Entries)
                {
                    ChatStore.ValidateCloudHistory(e);
                    if (scan.Entries.TryGetValue(e.SourceMessageId, out var known))
                    {
                        if (known != e) throw new ConflictException("Cloud message changed during catch-up.");
                        continue;
                    }
                    if (previousOldest is not null && StrictlyAfter(e, previousOldest))
                        throw new ValidationException("Catch-up page crosses its verified boundary.");
                    scan.Entries.Add(e.SourceMessageId, e);
                    scan.Characters += e.Text.Length + (e.BodyPreview?.Length ?? 0);
                    if (scan.Entries.Count > ChatStore.MaxCatchupEntries || scan.Characters > ChatStore.MaxCatchupChars)
                        throw new ValidationException("Catch-up storage budget exhausted.");
                }
                scan.PageCount++;
                scan.ConsecutiveFailures = 0;
                if (page.NextOlderCursor is { } following) scan.Cursors.Add(following);
                scan.Cursor = page.NextOlderCursor;
                // Unknown initial watermark: first real page is the silent
                // baseline. A positively empty previous history requires
                // terminal. Equal time with no order cannot prove the boundary.
                var reached = scan.Cursor is null ||
                    (!scan.Baseline.Established && scan.Entries.Count > 0) ||
                    scan.Entries.Values.Any(e => AtOrBefore(e, scan.Baseline)) ||
                    (previousOldest is null && scan.Baseline.LatestTicks.HasValue &&
                     scan.Entries.Count > 0 && scan.Entries.Values.All(e =>
                        e.CreatedAt.UtcTicks <= scan.Baseline.LatestTicks && !scan.Baseline.IsNewer(e)));
                if (page.MayHaveGaps || scan.MayHaveGaps)
                {
                    var firstPartial = !scan.MayHaveGaps;
                    scan.MayHaveGaps = true;
                    // The adapter has supplied authentic identified entries,
                    // not a proof of the requested span. Publish them without
                    // advancing the verified watermark, consuming the candidate,
                    // removing existing rows, or declaring an exhausted range.
                    var observed = firstPartial ? scan.Entries.Values.AsEnumerable() : page.Entries;
                    foreach (var chunk in observed.Chunk(100))
                    {
                        store.ApplyPartialCloudHistory(thread.Metadata.Identity, chunk);
                        Merge(window, store.ReadCloudHistoryEntries(thread.Metadata.Identity,
                            chunk.Select(e => e.SourceMessageId).ToArray()));
                    }
                    if (firstPartial && scan.Entries.Count == 0)
                        store.ApplyPartialCloudHistory(thread.Metadata.Identity, []);
                    var boundary = scan.Entries.Values.OrderBy(e => e.CreatedAt)
                        .ThenBy(e => e.SourceOrder ?? -1).FirstOrDefault();
                    // A repeated latest partial refresh should not undo older
                    // progress made using the tentative continuation.
                    var keepCursor = window.Initialized && !window.CursorVerified &&
                        window.CursorBoundary is { } existingBoundary &&
                        (boundary is null || StrictlyAfter(boundary, existingBoundary) || firstPartial && boundary == existingBoundary);
                    window.MayHaveGaps = true;
                    window.CursorVerified = false;
                    window.VerifiedVisibleIds.Clear();
                    if (!keepCursor)
                    {
                        window.CursorBoundary = boundary;
                        window.Cursor = scan.Cursor;
                        window.OlderCursors.Clear();
                        foreach (var visited in scan.Cursors) window.OlderCursors.Add(visited);
                        if (window.Cursor is not null) window.OlderCursors.Remove(window.Cursor);
                    }
                    window.Initialized = true;
                    window.Notice = GapNotice;
                    s.Observed[thread.ThreadId] = store.ListCloudConversations(s.Provider, s.Scope)
                        .Single(t => t.ThreadId == thread.ThreadId);
                    // Continue this bounded pass along the returned cursor,
                    // but never certify any range downstream of the gap.
                    if (reached || scan.PageCount >= maxPages)
                    {
                        window.PendingCatchup = null;
                        return;
                    }
                    continue;
                }
                if (!reached)
                {
                    if (scan.PageCount >= maxPages)
                        throw new ValidationException("Catch-up page budget exhausted.");
                    continue;
                }
                var entries = scan.Entries.Values.ToArray();
                var ordered = entries.OrderBy(e => e.CreatedAt).ThenBy(e => e.SourceOrder ?? -1).ToArray();
                var oldest = ordered.FirstOrDefault();
                // Preserve the old same-session range only if the oldest new
                // row is an exact overlap and every retained row is provably
                // older. Never carry forward a cursor from an unverified preview.
                var retained = Array.Empty<CloudCachedMessage>();
                var nextCursor = scan.Cursor;
                var preserveOlder = window.Initialized && window.CursorVerified && !window.MayHaveGaps &&
                    scan.Cursor is not null && oldest is not null &&
                    window.Visible.Values.Any(m => m.Entry == oldest);
                if (preserveOlder)
                {
                    var existing = window.Visible.Values.Where(m => !scan.Entries.ContainsKey(m.Entry.SourceMessageId)).ToArray();
                    // Incomparable equal-time IDs cannot establish ordering.
                    if (existing.All(m => StrictlyAfter(oldest!, m.Entry)))
                    {
                        retained = existing;
                        nextCursor = window.Cursor;
                    }
                    else preserveOlder = false;
                }
                store.ApplyCloudCatchup(thread.Metadata.Identity, entries, nextCursor, scan.Baseline, scan.Revision,
                    retained.Select(m => m.Entry).ToArray(), clearGap: scan.Cursor is null);
                window.MayHaveGaps = window.MayHaveGaps && scan.Cursor is not null;
                window.CursorVerified = true;
                window.CursorBoundary = preserveOlder && retained.Length > 0
                    ? Ordered(retained).First().Entry : oldest;
                var verified = entries.Chunk(100)
                    .SelectMany(chunk => store.ReadCloudHistoryEntries(thread.Metadata.Identity,
                        chunk.Select(e => e.SourceMessageId).ToArray())).ToArray();
                if (!window.MayHaveGaps) window.Visible.Clear();
                Merge(window, retained);
                Merge(window, verified);
                window.VerifiedVisibleIds.Clear();
                foreach (var row in retained.Concat(verified)) window.VerifiedVisibleIds.Add(row.MessageId);
                if (!preserveOlder) window.OlderCursors.Clear();
                foreach (var visited in scan.Cursors) window.OlderCursors.Add(visited);
                window.Cursor = nextCursor;
                window.Initialized = true;
                window.PendingCatchup = null;
                window.Notice = window.MayHaveGaps ? GapNotice : null;
                s.Observed[thread.ThreadId] = store.ListCloudConversations(s.Provider, s.Scope)
                    .Single(t => t.ThreadId == thread.ThreadId);
                if (store.ReadCloudRefreshCandidate(thread.Metadata.Identity) is { } remaining)
                    s.PendingChanges[thread.ThreadId] = remaining;
                else s.PendingChanges.Remove(thread.ThreadId);
                return;
            }
        }
        lock (gate) if (active == s)
            window.Notice = NoticeFor(window, "変更された履歴の照合を継続します。");
    }

    private static bool StrictlyAfter(CloudHistoryEntry a, CloudHistoryEntry b) =>
        a.CreatedAt > b.CreatedAt || a.CreatedAt == b.CreatedAt &&
            a.SourceOrder.HasValue && b.SourceOrder.HasValue && a.SourceOrder > b.SourceOrder;

    private static bool AtOrBefore(CloudHistoryEntry entry, ChatStore.Observation baseline) =>
        baseline.Established && baseline.LatestTicks.HasValue &&
        (entry.CreatedAt.UtcTicks < baseline.LatestTicks ||
         entry.CreatedAt.UtcTicks == baseline.LatestTicks && baseline.LatestOrder.HasValue &&
         entry.SourceOrder.HasValue && entry.SourceOrder <= baseline.LatestOrder);

    private HistoryWindow CreatePreview(CloudConversationIdentity identity)
    {
        var window = new HistoryWindow { MayHaveGaps = store.ReadCloudHistoryGap(identity) };
        var saved = store.ReadCloudSavedRange(identity);
        // Persisted former cursor/terminal are evidence, not authority in the
        // current session. Deliberately re-establish it from the latest page.
        Merge(window, saved?.Messages ?? store.ReadCloudHistory(identity).Messages);
        if (window.MayHaveGaps)
        {
            Merge(window, store.ReadCloudHistory(identity, limit: 100).Messages);
            window.Notice = GapNotice;
        }
        else if (window.Visible.Count > 0) window.Notice = "保存済み履歴（現在の連続範囲は未確認）";
        return window;
    }

    public void MarkRead(Guid session, IReadOnlyList<string> messages, bool bookmark = false)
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
                    requested.Contains(id) && (bookmark ? s.BookmarkOffered.Contains(id) :
                        window.Visible.TryGetValue(id, out var item) && item.Entry.HasCompleteFinalAnswer)).ToArray();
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

    private const string GapNotice = "履歴欠損の可能性あり（取得済み発言を表示）";

    private static string NoticeFor(HistoryWindow window, string notice) =>
        window.MayHaveGaps ? GapNotice + "。" + notice :
        !window.Initialized && window.Visible.Count > 0 ? "保存済み履歴（現在の連続範囲は未確認）。" + notice : notice;

    private static bool ValidCursor(string? cursor) => cursor is null || cursor.Length is >= 1 and <= 8192;
    private static IEnumerable<CloudCachedMessage> Ordered(IEnumerable<CloudCachedMessage> entries) =>
        entries.OrderBy(m => m.Entry.CreatedAt).ThenBy(m => m.Entry.SourceOrder ?? -1)
            .ThenBy(m => m.Entry.SourceMessageId, StringComparer.Ordinal);

    private static void Merge(HistoryWindow window, IEnumerable<CloudCachedMessage> messages)
    {
        foreach (var message in messages) window.Visible[message.MessageId] = message;
    }
}
