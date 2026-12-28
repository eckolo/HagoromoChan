using System.Windows;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    private CloudConversationThread[] _cloudThreads = [];
    private readonly Dictionary<string,CloudSendStatus[]> _cloudSendStatuses=new(StringComparer.Ordinal);
    private CloudCachedMessage[] _cloudHistory = [];
    private CloudThreadHistoryState[] _cloudStates = [];
    private long _cloudViewGeneration;
    private string? _cloudViewProvider;
    private string? _cloudViewScope;
    private CloudViewRecovery? _cloudRecovery;
    private HashSet<string> _dotUnread = new(StringComparer.Ordinal);
    private HashSet<string> _cloudUnread = new(StringComparer.Ordinal);
    private CloudUnreadOutsideRange[] _cloudUnreadOutsideRange = [];
    private sealed record CloudUnreadNavigation(string ThreadId, string MessageId, long Intent, long Generation)
    {
        public HashSet<(bool Latest, string? Before)> Requested { get; } = [];
    }
    private CloudUnreadNavigation? _cloudUnreadNavigation;
    // Preserve the closed/removed external destination boundary for any
    // outstanding draft. A disconnected external destination is not Dot.
    private readonly Dictionary<string, CloudConversationIdentity> _knownCloudDestinations = new(StringComparer.Ordinal);
    private readonly HashSet<(string ThreadId, string? Before)> _cloudPageRequests = [];
    private readonly System.Windows.Controls.TextBlock _composerCloudMetadata = Label("", 10);

    internal event Action<string, string?>? CloudHistoryRequested;
    internal event Action<IReadOnlyList<string>>? CloudHistoryRead;
    internal event Action<IReadOnlyList<string>>? CloudBookmarkRead;
    internal int CombinedUnreadCount => _unread.Count + _cloudUnreadOutsideRange.Sum(item => item.Count);
    internal IReadOnlyCollection<string> CloudUnreadIds => _cloudUnread;
    internal bool DraftTargetsCloud => _drafts.Destination.ThreadId is { } id &&
        _knownCloudDestinations.ContainsKey(id);

    internal CloudSendTarget? CloudDraftSendTarget => CloudThread(_drafts.Destination.ThreadId) is { } row
        ? new(row.ThreadId,row.Metadata.Identity,row.Metadata.Kind) : null;

    internal CloudSendTarget[] CloudSendPollTargets()
    {
        var ids=new[]{_drafts.Destination.ThreadId,_openedThread}.Concat(
            _renderedRows.Select(row=>row.ThreadId)).OfType<string>()
            .Distinct(StringComparer.Ordinal).Take(8);
        return ids.Select(CloudThread).OfType<CloudConversationThread>()
            .Select(row=>new CloudSendTarget(row.ThreadId,row.Metadata.Identity,row.Metadata.Kind)).ToArray();
    }

    internal void SetCloudSendStatuses(long generation,CloudSendTarget target,CloudSendStatus[] statuses)
    {
        if(generation!=_cloudViewGeneration || CloudThread(target.ThreadId) is not { } current ||
            current.Metadata.Identity!=target.Identity || current.Metadata.Kind!=target.Kind) return;
        if(statuses is null || statuses.Any(row=>row.ThreadId!=target.ThreadId || row.RequestId==Guid.Empty || !CloudSendPresentation.ValidStopState(row) ||
            row.LocalInputText is not null && (row.Origin!=CloudSendOrigin.UserSsp ||
                row.CreatedAt is null || !CloudSendPresentation.Fits(row.LocalInputText))) ||
            statuses.Select(row=>row.RequestId).Distinct().Count()!=statuses.Length)
            throw new ArgumentException("Cloud send status scope mismatch.");
        if(_cloudSendStatuses.TryGetValue(target.ThreadId,out var prior)&&prior.SequenceEqual(statuses))return;
        var before=prior??[];
        var affected=before.Concat(statuses).Select(row=>row.CandidateUserId).OfType<string>()
            .Distinct(StringComparer.Ordinal);
        var headerChanged=affected.Any(sourceId=>
            CloudSendPresentation.OriginLabel(target.ThreadId,sourceId,before)!=
            CloudSendPresentation.OriginLabel(target.ThreadId,sourceId,statuses));
        _cloudSendStatuses[target.ThreadId]=statuses.ToArray();
        if(before.Any(row=>row.LocalInputText is not null) || statuses.Any(row=>row.LocalInputText is not null))
        {
            _lastConversationPlan=null;
            ReprojectCombinedHistory();
        }
        else if(headerChanged)
        {
            // Origin is view metadata outside the immutable M05 HistoryRow.
            // EquivalentHistory otherwise sees an identical plan and skips
            // ConfigureHistoryCard/ApplyHistoryHeader on retained cards.
            _lastConversationPlan=null;
            RequestArrange();
        }
    }

    private CloudSendStatus[] CloudSendHistoryRows() => _cloudSendStatuses.Values.SelectMany(rows=>rows).ToArray();

    private string? CloudSendOriginLabel(HistoryRow row) =>
        row.LocalCloudSubmission ? "あなた" : row.ThreadId is { } id && row.CloudEntry is {Role:"user"} entry &&
        _cloudSendStatuses.TryGetValue(id,out var statuses)
            ? CloudSendPresentation.OriginLabel(id,entry.SourceMessageId,statuses):null;

    private CloudConversationThread? CloudThread(string? id) =>
        id is null ? null : _cloudThreads.FirstOrDefault(t => t.ThreadId == id);

    private bool ContainsThread(string? id) =>
        id is not null && (_allMessages.Any(message => message.Thread?.ThreadId == id) ||
            CloudThread(id) is not null);

    // The controller supplies only the current authorized scope. Reject a
    // mixed snapshot before changing view state; discarded scope is not
    // shown even if a stale history callback arrives.
    internal void UpdateCloudHistory(long generation, string provider, string accountScope,
        IReadOnlyList<CloudConversationThread> catalog,
        IReadOnlyList<CloudCachedMessage> cache, IReadOnlyList<CloudThreadHistoryState> states,
        IEnumerable<string> unread) =>
        UpdateCloudHistoryWithUnread(generation, provider, accountScope, catalog, cache, states, unread, []);

    internal void UpdateCloudHistoryWithUnread(long generation, string provider, string accountScope,
        IReadOnlyList<CloudConversationThread> catalog,
        IReadOnlyList<CloudCachedMessage> cache, IReadOnlyList<CloudThreadHistoryState> states,
        IEnumerable<string> unread, IReadOnlyList<CloudUnreadOutsideRange> outside) =>
        UpdateCloudHistoryWithBookmarks(generation, provider, accountScope, catalog, cache, states, unread, outside, [], []);

    internal void UpdateCloudHistoryWithBookmarks(long generation, string provider, string accountScope,
        IReadOnlyList<CloudConversationThread> catalog,
        IReadOnlyList<CloudCachedMessage> cache, IReadOnlyList<CloudThreadHistoryState> states,
        IEnumerable<string> unread, IReadOnlyList<CloudUnreadOutsideRange> outside,
        IReadOnlyList<CloudCachedMessage> bookmarks, IReadOnlyList<string> bookmarkUnread)
    {
        if (generation <= 0 || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(accountScope))
            throw new ArgumentException("Cloud view scope is invalid.");
        if (generation < _cloudViewGeneration) return; // late snapshot from a prior authorized view
        if (generation == _cloudViewGeneration &&
            (_cloudViewProvider != provider || _cloudViewScope != accountScope))
            throw new ArgumentException("Cloud view changed scope without a new generation.");
        var threads = catalog.ToDictionary(t => t.ThreadId, StringComparer.Ordinal);
        if (catalog.Any(t => t.Metadata.Identity.Provider != provider || t.Metadata.Identity.AccountScope != accountScope) ||
            cache.Any(m => !threads.ContainsKey(m.ThreadId)) ||
            bookmarks.Any(m => !threads.ContainsKey(m.ThreadId) ||
                !(m.Entry is { Role: "user", BodyComplete: true } || m.Entry.HasCompleteFinalAnswer) ||
                _allMessages.Any(dot => dot.Id == m.MessageId) ||
                cache.Any(existing => existing.MessageId == m.MessageId &&
                    (existing.ThreadId != m.ThreadId || existing.Entry.SourceMessageId != m.Entry.SourceMessageId))) ||
            bookmarks.Select(m => m.MessageId).Distinct(StringComparer.Ordinal).Count() != bookmarks.Count ||
            bookmarkUnread.Any(id => !bookmarks.Any(m => m.MessageId == id && m.Entry.HasCompleteFinalAnswer)) ||
            states.Any(s => !threads.ContainsKey(s.ThreadId)) ||
            cache.Select(m => m.MessageId).Distinct(StringComparer.Ordinal).Count() != cache.Count ||
            cache.Any(item => _allMessages.Any(dot => dot.Id == item.MessageId)) ||
            states.Select(s => s.ThreadId).Distinct(StringComparer.Ordinal).Count() != states.Count ||
            catalog.Any(t => _allMessages.Any(m => m.Thread?.ThreadId == t.ThreadId)) ||
            catalog.Any(t => _knownCloudDestinations.TryGetValue(t.ThreadId, out var known) && known != t.Metadata.Identity))
            throw new ArgumentException("Cloud history snapshot has an invalid conversation scope.");
        var provisional = states.Where(s => s.CatalogPending).Select(s => s.ThreadId)
            .ToHashSet(StringComparer.Ordinal);
        if (cache.Any(m => provisional.Contains(m.ThreadId)) || bookmarks.Any(m => provisional.Contains(m.ThreadId)) ||
            outside.Any(m => provisional.Contains(m.ThreadId)) ||
            catalog.Any(t => provisional.Contains(t.ThreadId) && t.Metadata.LatestExcerpt is not null))
            throw new ArgumentException("Provisional catalog rows cannot expose history.");
        var allUnread = unread.ToHashSet(StringComparer.Ordinal);
        // Do not accept a synthetic count or a foreign/visible target as an
        // outside-window position. Keep the unread identifiers unmodified.
        if (outside.Select(item => item.ThreadId).Distinct(StringComparer.Ordinal).Count() != outside.Count ||
            outside.Select(item => item.OldestMessageId).Distinct(StringComparer.Ordinal).Count() != outside.Count ||
            outside.Any(item => !threads.ContainsKey(item.ThreadId) || item.Count <= 0 ||
                !allUnread.Contains(item.OldestMessageId) ||
                cache.Any(message => message.MessageId == item.OldestMessageId) ||
                _allMessages.Any(message => message.Id == item.OldestMessageId)))
            throw new ArgumentException("Cloud unread range is invalid.");
        var knownMessageIds = cache.Where(m => m.Entry.HasCompleteFinalAnswer).Select(m => m.MessageId).ToHashSet(StringComparer.Ordinal);
        var unreadSet = allUnread.Where(knownMessageIds.Contains).ToHashSet(StringComparer.Ordinal);
        if (bookmarkUnread.Any(id => !allUnread.Contains(id)))
            throw new ArgumentException("Cloud bookmark unread state is invalid.");
        var selectedBookmarks = bookmarks.Where(m => _bookmarks.Contains(m.MessageId)).ToArray();
        var selectedUnread = bookmarkUnread.Where(_bookmarks.Contains).ToHashSet(StringComparer.Ordinal);
        if (outside.Sum(item => (long)item.Count) > allUnread.Count - unreadSet.Count)
            throw new ArgumentException("Cloud unread range count is inconsistent.");
        var scopeChanged = generation != _cloudViewGeneration;
        var detachedDraft = false;
        if (scopeChanged)
        {
            _cloudViewGeneration = generation;
            _cloudViewProvider = provider;
            _cloudViewScope = accountScope;
            _cloudPageRequests.Clear();
            if(_cloudSendStatuses.Count!=0)_lastConversationPlan=null;
            _cloudSendStatuses.Clear();
            _cloudUnreadNavigation = null;
            // Old draft survives in its own buffer, but it cannot become
            // the new account's visible or sendable draft.
            if (DraftTargetsCloud && !threads.ContainsKey(_drafts.Destination.ThreadId!))
            {
                _drafts.Observe(null);
                _drafts.Toggle();
                detachedDraft = true;
            }
            foreach (var id in _knownCloudDestinations.Keys.Where(id => !threads.ContainsKey(id)))
                _knownThreadTitles.Remove(id);
        }
        if (!scopeChanged && _cloudThreads.SequenceEqual(catalog) && _cloudHistory.SequenceEqual(cache) &&
            _cloudStates.SequenceEqual(states) && _cloudUnread.SetEquals(unreadSet) &&
            _cloudBookmarkHistory.SequenceEqual(selectedBookmarks) && _cloudBookmarkUnread.SetEquals(selectedUnread) &&
            _cloudUnreadOutsideRange.SequenceEqual(outside))
        {
            ContinueCloudUnreadNavigation();
            return;
        }
        // A new/updated authorized view releases only finished requests.
        var previous = _cloudStates.ToDictionary(s => s.ThreadId, StringComparer.Ordinal);
        var previousOpened = !scopeChanged && _openedThread is { } opened &&
            previous.GetValueOrDefault(opened)?.CatalogPending == true ? opened : null;
        foreach (var state in states)
            if (!state.Loading && previous.GetValueOrDefault(state.ThreadId) != state)
                _cloudPageRequests.RemoveWhere(r => r.ThreadId == state.ThreadId);
        // Advancing to an older cached boundary also releases an old anchor.
        foreach (var group in cache.GroupBy(m => m.ThreadId))
        {
            var oldest = group.OrderBy(m => m.Entry.CreatedAt).ThenBy(m => m.Entry.SourceOrder ?? -1)
                .ThenBy(m => m.Entry.SourceMessageId, StringComparer.Ordinal).First().MessageId;
            if (OldestCloudMessage(group.Key) != oldest)
                _cloudPageRequests.RemoveWhere(r => r.ThreadId == group.Key && r.Before is not null);
        }
        foreach (var thread in catalog) _knownCloudDestinations[thread.ThreadId] = thread.Metadata.Identity;
        _cloudPageRequests.RemoveWhere(r => !threads.ContainsKey(r.ThreadId));
        _cloudThreads = catalog.ToArray();
        _cloudHistory = cache.ToArray();
        _cloudBookmarkHistory = selectedBookmarks;
        _cloudBookmarkUnread = selectedUnread;
        _cloudStates = states.ToArray();
        _cloudUnread = unreadSet;
        _cloudUnreadOutsideRange = outside.ToArray();
        ReprojectCombinedHistory();
        if (previousOpened is not null && _openedThread == previousOpened &&
            threads.ContainsKey(previousOpened) && !_cloudStates.Any(s => s.ThreadId == previousOpened && s.CatalogPending))
            RequestCloudHistory(previousOpened, older: false);
        ContinueCloudUnreadNavigation();
        if (detachedDraft) RefreshDraftSurface();
        else DraftChanged?.Invoke();
    }

    internal void ClearCloudHistory(long generation)
    {
        _cloudRecovery = null;
        UpdateCloudHistory(generation, "disconnected", "disconnected", [], [], [], []);
    }

    // Transport uncertainty must hide history immediately, just as a
    // revocation does. Keep only navigation IDs for a possible same-session
    // recovery. Draft text already lives in its separate destination buffer.
    internal void SuspendCloudHistory(long generation, Guid session)
    {
        if (generation <= _cloudViewGeneration) return;
        if (_cloudViewProvider is { } provider && _cloudViewScope is { } scope)
        {
            var opened = CloudThread(_openedThread)?.ThreadId;
            var draft = DraftTargetsCloud ? _drafts.Destination.ThreadId : null;
            var anchor = _history.FirstOrDefault(r => r.Id == _anchorId);
            if (opened is not null || draft is not null || CloudThread(anchor?.ThreadId) is not null)
                _cloudRecovery = new(session, provider, scope, _conversationIntent, opened, draft,
                    _anchorId, _returnAnchor, _pinnedHistoryAnchor, _expandedHistoryCard, _chronological, _detailEndAnchor);
        }
        UpdateCloudHistory(generation, "disconnected", "disconnected", [], [], [], []);
    }

    // Call only after a full authorized snapshot has been accepted. A
    // different session/scope, revocation, or user navigation consumes the
    // checkpoint without changing their current view.
    internal bool RestoreCloudHistory(Guid session)
    {
        var saved = _cloudRecovery;
        _cloudRecovery = null;
        if (saved is null || _composing || !saved.Matches(session, _cloudViewProvider, _cloudViewScope, _conversationIntent))
            return false;
        if (saved.OpenedThread is not null &&
            (CloudThread(saved.OpenedThread) is null || saved.DraftThread != saved.OpenedThread)) return false;
        if (saved.DraftThread is not null && CloudThread(saved.DraftThread) is null) return false;
        if (saved.OpenedThread is { } opened)
        {
            _openedThread = opened;
            _returnAnchor = saved.ReturnAnchor;
            _chronological = saved.Chronological;
            _anchorId = null;
        }
        if (saved.DraftThread is { } draft) _drafts.Observe(draft, explicitOpen: true);
        ProjectHistory();
        // If the exact row is no longer in the verified range, remain in the
        // same thread (when still authorized) rather than fabricate an anchor.
        bool Present(string? id) => id is not null && _history.Any(r => r.Id == id);
        if (Present(saved.Anchor)) _anchorId = saved.Anchor;
        _pinnedHistoryAnchor = Present(saved.PinnedAnchor) ? saved.PinnedAnchor : null;
        _expandedHistoryCard = Present(saved.ExpandedCard) ? saved.ExpandedCard : null;
        _detailEndAnchor = saved.OpenedThread == _openedThread && Present(saved.DetailEnd) ? saved.DetailEnd : null;
        if (_expandedHistoryCard is { } expanded) _historyPresentation.Expand(expanded);
        RefreshDraftSurface();
        if (ConversationOpen) RequestArrange();
        return true;
    }

    internal void ReleaseCloudHistoryRequest(string threadId, string? beforeMessageId) =>
        _cloudPageRequests.Remove((threadId, beforeMessageId));

    private void ReprojectCombinedHistory()
    {
        // The exact bookmark cache is only used to resolve displayed IDs.
        // It never participates in the provider cursor or unread totals.
        var cloudRows = ConversationHistory.Project([], _cloudUnread, true, null, _cloudThreads,
            _cloudBookmarkHistory.Concat(_cloudHistory).DistinctBy(m => m.MessageId, StringComparer.Ordinal).ToArray(),
            cloudSends:CloudSendHistoryRows());
        _historyById = _allMessages.Concat(cloudRows.Select(r => r.Message!))
            .ToDictionary(message => message.Id, StringComparer.Ordinal);
        _historyPresentation.KeepOnly(_historyById.Keys.ToHashSet(StringComparer.Ordinal));
        _unread = _dotUnread.Concat(_cloudUnread).ToHashSet(StringComparer.Ordinal);
        ProjectHistory();
        UnreadButton.Content = $"新着 {CombinedUnreadCount}";
        UnreadButton.Visibility = CombinedUnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCloudUnreadTooltip();
        if (ConversationOpen) RequestArrange();
    }

    private void UpdateCloudUnreadTooltip(string? extra = null)
    {
        var hiddenCount = _cloudUnreadOutsideRange.Sum(item => item.Count);
        UnreadButton.ToolTip = hiddenCount == 0 ? "新着を表示" :
            $"新着を表示（取得範囲外 {hiddenCount} 件）" + (extra is null ? "" : "。 " + extra);
    }

    private void OpenCloudUnreadOutsideRange(CloudUnreadOutsideRange target)
    {
        RecordConversationInput(restart: true);
        if (_openedThread != target.ThreadId)
        {
            EnterThread(target.ThreadId, _openedThread is null ? _anchorId : _returnAnchor);
        }
        // This is location, not a thread-open read gesture. Never read a
        // different displayed answer while searching for the requested ID.
        ArrangeHistoryAtRecentRange(showHistory: true);
        _cloudUnreadNavigation = new(target.ThreadId, target.OldestMessageId,
            _conversationIntent, _cloudViewGeneration);
        UpdateCloudUnreadTooltip("対象の履歴を確認中");
        ContinueCloudUnreadNavigation();
        VisibilityChanged?.Invoke();
    }

    private void ContinueCloudUnreadNavigation()
    {
        if (_cloudUnreadNavigation is not { } target) return;
        if (_closing || _composing || BookmarkViewOpen || target.Intent != _conversationIntent ||
            target.Generation != _cloudViewGeneration || _openedThread != target.ThreadId)
        {
            _cloudUnreadNavigation = null;
            return;
        }
        if (_cloudUnread.Contains(target.MessageId) && _historyById.ContainsKey(target.MessageId))
        {
            _cloudUnreadNavigation = null;
            OpenUnreadMessage(target.MessageId);
            return;
        }
        if (!_cloudUnreadOutsideRange.Any(item => item.ThreadId == target.ThreadId && item.OldestMessageId == target.MessageId))
        {
            _cloudUnreadNavigation = null;
            return;
        }
        var state = _cloudStates.FirstOrDefault(item => item.ThreadId == target.ThreadId);
        if (state?.Loading == true) return;
        if ((state is { VerifiedRange: true, HasMoreOlder: false } && target.Requested.Count > 0) || target.Requested.Count >= 8)
        {
            _cloudUnreadNavigation = null;
            UpdateCloudUnreadTooltip("対象は現在の履歴範囲外です。新着から再確認できます。");
            return;
        }
        var latest = state is not { VerifiedRange: true } &&
            state is not { HistoryMayHaveGaps: true, HasMoreOlder: true } ||
            state is { HasMoreOlder: false };
        var before = latest ? null : OldestCloudMessage(target.ThreadId);
        if (target.Requested.Contains((latest, before)))
        {
            // The same completed boundary has no progress (or is still
            // waiting for a snapshot). Never issue a tight retry loop.
            UpdateCloudUnreadTooltip("同じ履歴境界です。未取得なら新着から再確認できます。");
            return;
        }
        if (RequestCloudHistory(target.ThreadId, older: !latest))
            target.Requested.Add((latest, before));
    }

    private bool OpenedCloudHasGap => !BookmarkViewOpen && CloudThread(_openedThread) is { } cloud &&
        _cloudStates.Any(s => s.ThreadId == cloud.ThreadId && s.HistoryMayHaveGaps);

    private string? OpenedCloudNotice()
    {
        if (BookmarkViewOpen || CloudThread(_openedThread) is not { } thread) return null;
        var state = _cloudStates.FirstOrDefault(s => s.ThreadId == thread.ThreadId);
        if (state is { HistoryMayHaveGaps: true })
            return state.Loading ? "履歴欠損の可能性あり・同期中" :
                state.ReadFailed ? state.HasMoreOlder ? "履歴欠損・取得失敗（↑で再取得）" : "履歴欠損・取得失敗（再確認待ち）" :
                state.HasMoreOlder ? "履歴欠損の可能性あり（↑で前の履歴を取得）" :
                "履歴欠損の可能性あり（続きの取得先未確認）";
        if (state?.Loading == true) return state.VerifiedRange || string.IsNullOrWhiteSpace(state.Notice)
            ? "クラウド履歴を同期中" : state.Notice + "・同期中";
        if (!string.IsNullOrWhiteSpace(state?.Notice)) return state.Notice;
        var entries = _cloudHistory.Where(m => m.ThreadId == thread.ThreadId).Select(m => m.Entry).ToArray();
        if (entries.Length > 0)
        {
            var missing = entries.Count(e => !e.BodyComplete);
            var unknown = entries.Count(e => e.Role == "assistant" && !e.FinalAssistantAnswer && e.FinalityKnown == false);
            return missing + unknown == 0 ? null : string.Join("・",
                new[] { missing > 0 ? $"本文取得不可 {missing} 件" : null,
                    unknown > 0 ? $"回答確定未確認 {unknown} 件" : null }.Where(t => t is not null));
        }
        return state is { HasMoreOlder: false } ? "取得できる履歴はありません。" : "クラウド履歴は未取得です。";
    }

    private bool CanRequestOlderCloudPage
    {
        get
        {
            if (BookmarkViewOpen || CloudHistoryRequested is null || CloudThread(_openedThread) is not { } opened) return false;
            var state = _cloudStates.FirstOrDefault(s => s.ThreadId == opened.ThreadId);
            if (state is { Loading: true } or { HasMoreOlder: false } or { CatalogPending: true }) return false;
            return !_cloudPageRequests.Contains((opened.ThreadId, OldestCloudMessage(opened.ThreadId)));
        }
    }

    private string? OldestCloudMessage(string threadId) =>
        _cloudHistory.Where(m => m.ThreadId == threadId)
            .OrderBy(m => m.Entry.CreatedAt).ThenBy(m => m.Entry.SourceOrder ?? -1)
            .ThenBy(m => m.Entry.SourceMessageId, StringComparer.Ordinal).FirstOrDefault()?.MessageId;

    private bool RequestCloudHistory(string? threadId, bool older)
    {
        if (BookmarkViewOpen || CloudHistoryRequested is null || CloudThread(threadId) is not { } thread) return false;
        var before = older ? OldestCloudMessage(thread.ThreadId) : null;
        if (older && !CanRequestOlderCloudPage) return false;
        if (_cloudStates.Any(s => s.ThreadId == thread.ThreadId && (s.Loading || s.CatalogPending))) return false;
        if (!_cloudPageRequests.Add((thread.ThreadId, before))) return false;
        CloudHistoryRequested.Invoke(thread.ThreadId, before);
        UpdateHistoryScrollBar();
        return true;
    }

    private void MarkCombinedHistoryRead(IReadOnlyList<string> ids)
    {
        var local = ids.Where(id => _allMessages.Any(message => message.Id == id)).ToArray();
        var external = ids.Where(_cloudUnread.Contains).ToArray();
        if (local.Length > 0) _markRead(local);
        if (external.Length > 0) CloudHistoryRead?.Invoke(external);
    }
}
