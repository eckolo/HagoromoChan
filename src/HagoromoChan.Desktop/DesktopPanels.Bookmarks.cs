using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    private HashSet<string> _bookmarks = new(StringComparer.Ordinal);
    private CloudCachedMessage[] _cloudBookmarkHistory = [];
    private HashSet<string> _cloudBookmarkUnread = new(StringComparer.Ordinal);

    private sealed record BookmarkReturn(string? Anchor, string? Pinned, string? Expanded, string? DetailEnd,
        IReadOnlyDictionary<string, double> Offsets, HistoryPresentation.LayoutSnapshot Layout,
        HashSet<string> Displayed, HashSet<string> Sources, HashSet<string> Images);
    private BookmarkReturn? _bookmarkReturn;
    private bool BookmarkViewOpen => _bookmarkReturn is not null;
    private bool HasVisibleBookmark => HistoryOpen && Conversation.IsVisible && !_historyReadMaskedByRetreat &&
        HistoryIdlePresentation.HasVisibleBookmark(_bookmarks, _renderedKeys.Where(id =>
            _liveHistory.TryGetValue(id, out var card) && IsLaidOutHistoryCard(card.Card)));
    private bool IsHistoryUnread(string id) => _unread.Contains(id) ||
        _bookmarks.Contains(id) && _cloudBookmarkUnread.Contains(id);

    private void MarkHistoryCardRead(string id)
    {
        // Only this explicit card control can acknowledge the separately
        // offered exact cache row. Normal activation/navigation receipts keep
        // the original verified history-window rule.
        if (!_unread.Contains(id) && _bookmarks.Contains(id) && _cloudBookmarkUnread.Contains(id) &&
            _liveHistory.TryGetValue(id, out var card) && IsLaidOutHistoryCard(card.Card))
            CloudBookmarkRead?.Invoke([id]);
        else MarkCombinedHistoryRead([id]);
    }

    internal event Action<HashSet<string>>? BookmarksChanged;

    internal void SetBookmarks(IEnumerable<string> ids)
    {
        _bookmarks = ids.ToHashSet(StringComparer.Ordinal);
        ProjectHistory();
        if (ConversationOpen) RequestArrange();
    }

    private void ToggleBookmark(string id)
    {
        if (_closing || _composing || !_liveHistory.TryGetValue(id, out var card) ||
            !_historyStack.Offers(card.Card) || !_history.Any(row => row.Id == id && row.Message is not null &&
                (row.Bookmarkable || _bookmarks.Contains(id)))) return;
        RecordConversationInput(restart: true);
        if (!_bookmarks.Remove(id))
        {
            if (id.StartsWith("cloud_", StringComparison.Ordinal) &&
                _bookmarks.Count(item => item.StartsWith("cloud_", StringComparison.Ordinal)) >= 10000) return;
            _bookmarks.Add(id);
        }
        // A display mark never enters the read receipt or reception paths.
        BookmarksChanged?.Invoke(new HashSet<string>(_bookmarks, StringComparer.Ordinal));
        ProjectHistory();
        RequestArrange();
    }

    private void UpdateBookmarkMark(Button button, string id, bool available)
    {
        var marked = _bookmarks.Contains(id);
        button.Content = marked ? "★" : "☆";
        button.Background = marked ? Gold : ActionPaper;
        var atLimit = !marked && id.StartsWith("cloud_", StringComparison.Ordinal) &&
            _bookmarks.Count(item => item.StartsWith("cloud_", StringComparison.Ordinal)) >= 10000;
        button.IsEnabled = (available || marked) && !atLimit;
        button.Opacity = button.IsEnabled ? 1 : .45;
        DescribeButton(button, atLimit ? "外部ブックマークの上限（10,000件）" : !available && !marked ? "本文・回答確定未確認のためブックマークできません" :
            marked ? "ブックマークを解除" : "ブックマークに追加");
        ToolTipService.SetShowOnDisabled(button, true);
    }

    private void RefreshBookmarkButton()
    {
        _bookmarkMode.Content = BookmarkViewOpen ? "★" : "☆";
        _bookmarkMode.IsEnabled = HistoryOpen && (BookmarkViewOpen || _bookmarks.Count != 0);
        _bookmarkMode.Opacity = _bookmarkMode.IsEnabled ? 1 : .45;
        DescribeButton(_bookmarkMode, BookmarkViewOpen ? "元の履歴へ戻る" :
            _bookmarks.Count == 0 ? "ブックマークなし" : "ブックマークを表示");
        ToolTipService.SetShowOnDisabled(_bookmarkMode, true);
    }

    private void ToggleBookmarkView()
    {
        using var observation = BeginUserPresentationChange();
        if (_composing || !HistoryOpen) return;
        if (BookmarkViewOpen) ReturnFromBookmarks();
        else if (_bookmarks.Count != 0) OpenBookmarks(null);
    }

    private void OpenBookmarks(string? target)
    {
        if (_composing || !HistoryOpen || BookmarkViewOpen) return;
        _bookmarkReturn = new(_anchorId, _pinnedHistoryAnchor, _expandedHistoryCard, _detailEndAnchor,
            _renderedKeys.Where(id => _liveHistory.TryGetValue(id, out var card) && _historyStack.Offers(card.Card))
                .ToDictionary(id => id, id => _liveHistory[id].Body.VerticalOffset, StringComparer.Ordinal),
            _historyPresentation.CaptureLayout(), new(_displayedHistory, StringComparer.Ordinal),
            new(_historySourceViews, StringComparer.Ordinal), new(_historyImageOverrides, StringComparer.Ordinal));
        // Keep openedThread, chronological mode and selected draft exactly as
        // they were. Only the projected history and its anchor are temporary.
        RecordConversationInput(restart: true);
        _detailEndAnchor = null;
        _anchorId = _pinnedHistoryAnchor = _expandedHistoryCard = null;
        ProjectHistory();
        if (target is not null && _history.Any(row => row.Id == target))
        {
            _anchorId = _pinnedHistoryAnchor = target;
            _historyPresentation.Expand(target);
            _expandedHistoryCard = target;
        }
        else _anchorId = _history.LastOrDefault()?.Id;
        Arrange();
        VisibilityChanged?.Invoke();
    }

    private BookmarkReturn? RestoreBookmarkReturn()
    {
        if (_bookmarkReturn is not { } saved) return null;
        _bookmarkReturn = null;
        _anchorId = saved.Anchor;
        _pinnedHistoryAnchor = saved.Pinned;
        _expandedHistoryCard = saved.Expanded;
        _detailEndAnchor = saved.DetailEnd;
        _historyPresentation.RestoreLayout(saved.Layout);
        var valid = _historyById.Keys.ToHashSet(StringComparer.Ordinal);
        _historyPresentation.KeepOnly(valid);
        _displayedHistory = saved.Displayed.Where(valid.Contains).ToHashSet(StringComparer.Ordinal);
        _historySourceViews.Clear();
        _historySourceViews.UnionWith(saved.Sources.Where(valid.Contains));
        _historyImageOverrides.Clear();
        _historyImageOverrides.UnionWith(saved.Images.Where(valid.Contains));
        ProjectHistory();
        if (_expandedHistoryCard is { } expanded && _history.Any(row => row.Id == expanded))
            _historyPresentation.Expand(expanded);
        else _expandedHistoryCard = null;
        if (_pinnedHistoryAnchor is { } pin && !_history.Any(row => row.Id == pin))
            _pinnedHistoryAnchor = null;
        return saved;
    }

    private void ReturnFromBookmarks()
    {
        using var observation = BeginUserPresentationChange();
        if (!BookmarkViewOpen || _composing) return;
        RecordConversationInput(restart: true);
        var saved = RestoreBookmarkReturn();
        Arrange();
        if (saved is not null)
        {
            var returnIntent = _conversationIntent;
            Conversation.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closing || BookmarkViewOpen || !HistoryOpen || returnIntent != _conversationIntent) return;
                foreach (var (id, offset) in saved.Offsets)
                    if (_liveHistory.TryGetValue(id, out var card) && _historyStack.Offers(card.Card))
                        card.Body.ScrollToVerticalOffset(offset);
            }));
        }
        VisibilityChanged?.Invoke();
    }
}
