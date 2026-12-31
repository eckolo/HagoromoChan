using System.IO;
using System.Net.Http;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private Guid? _cloudSession;
    private Guid? _suspendedCloudSession;
    private long _cloudGeneration;
    private long? _cloudRevision;
    private CloudSyncStatus? _cloudSyncStatus;

    // Independent from Dot polling: slow external reads cannot delay reply
    // reconciliation or local sends. This loop never requests account access.
    private Task PollCloudAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(PollCloudViewsAsync(cancellationToken), PollReaderActivityAsync(cancellationToken));

    private async Task PollCloudViewsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var bookmarkIds = _preferences.BookmarkIds.Where(id => id.StartsWith("cloud_", StringComparison.Ordinal) &&
                    Guid.TryParseExact(id[6..], "N", out var value) && value != Guid.Empty).ToArray();
                var view = await _relay.GetCloudViewAsync(_cloudSession, _cloudRevision, cancellationToken, bookmarkIds);
                if (view is null)
                {
                    // The same authorized revision is already displayed.
                }
                else if (view.SessionId is not { } session)
                {
                    ClearCloudView();
                }
                else
                {
                    if (view.Provider is null || view.AccountScope is null || view.Catalog is null ||
                        view.History is null || view.States is null || session == Guid.Empty)
                        throw new InvalidDataException("クラウド会話の認可状態を確認できません。");
                    var sameSession = _cloudSession == session;
                    var prior = _panels.CloudUnreadIds.ToHashSet(StringComparer.Ordinal);
                    if (!sameSession)
                    {
                        _cloudGeneration++;
                        _cloudSession = session;
                    }
                    // Only the separately persisted, verified new-answer IDs
                    // are unread. Initial/backfill history cannot add badges.
                    if ((view.BookmarkHistory ?? []).Any(item => !bookmarkIds.Contains(item.MessageId, StringComparer.Ordinal)))
                        throw new InvalidDataException("未指定のクラウドブックマークが返されました。");
                    _panels.UpdateCloudHistoryWithBookmarks(_cloudGeneration, view.Provider, view.AccountScope,
                        view.Catalog, view.History, view.States, view.UnreadIds ?? [], view.UnreadOutsideRange ?? [],
                        view.BookmarkHistory ?? [], view.BookmarkUnreadIds ?? []);
                    if (_suspendedCloudSession.HasValue)
                    {
                        // Restore checks the exact session, provider, scope
                        // and user intent and consumes the checkpoint either way.
                        _panels.RestoreCloudHistory(session);
                        _suspendedCloudSession = null;
                    }
                    _cloudRevision = view.Revision > 0 ? view.Revision : null;
                    SetCloudSyncStatus(CloudSyncStatus.FromView(view));
                    if (sameSession && _panels.CloudUnreadIds.Any(id => !prior.Contains(id)))
                        _compactSuppressed = false;
                    // Do not present a different conversation or resolve a
                    // Dot request just because an external answer is unread.
                    _reactions.SetUnread(_panels.CombinedUnreadCount > 0, Environment.TickCount64);
                    RefreshStatus();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) when (IsRecoverable(error) || error is ArgumentException)
            {
                // Hide the external projection for any uncertain auth state.
                // Only transport failures may retain opaque navigation IDs.
                if (IsTransientCloudTransport(error)) SuspendCloudView();
                else ClearCloudView();
            }
            await Task.Delay(TimeSpan.FromSeconds(_cloudSession.HasValue ? 2 : 5), cancellationToken);
        }
    }

    private void SetCloudSyncStatus(CloudSyncStatus? status)
    {
        if (status is { NeedsAttention: true } && _cloudSyncStatus?.Phase != status.Phase)
            _compactSuppressed = false;
        _cloudSyncStatus = status;
    }

    private static bool IsTransientCloudTransport(Exception error) => error switch
    {
        HttpRequestException e => e.StatusCode is null || (int)e.StatusCode >= 500,
        OperationCanceledException => true,
        IOException when error is not InvalidDataException => true,
        _ => false
    };

    private void SuspendCloudView()
    {
        if (_cloudSession is not { } session) return;
        _suspendedCloudSession = session;
        _cloudSession = null;
        _cloudRevision = null; // force a complete revalidation, never a 204
        SetCloudSyncStatus(CloudSyncStatus.ConnectionRetry);
        _panels.SuspendCloudHistory(++_cloudGeneration, session);
        _reactions.SetUnread(_panels.CombinedUnreadCount > 0, Environment.TickCount64);
        RefreshStatus();
    }

    private void ClearCloudView()
    {
        if (_cloudSession is null && _suspendedCloudSession is null) return;
        _cloudSession = null;
        _suspendedCloudSession = null;
        _cloudRevision = null;
        SetCloudSyncStatus(null);
        _panels.ClearCloudHistory(++_cloudGeneration);
        _reactions.SetUnread(_panels.CombinedUnreadCount > 0, Environment.TickCount64);
        RefreshStatus();
    }

    private void MarkCloudRead(IReadOnlyList<string> messages) => _ = MarkCloudReadCore(messages, false);
    private void MarkCloudBookmarkRead(IReadOnlyList<string> messages) => _ = MarkCloudReadCore(messages, true);

    private async Task MarkCloudReadCore(IReadOnlyList<string> messages, bool bookmark)
    {
        if (_cloudSession is not { } s || messages.Count == 0) return;
        try
        {
            foreach (var batch in messages.Distinct(StringComparer.Ordinal).Chunk(1000))
                await _relay.MarkCloudReadAsync(new CloudReadMarkRequest(s, batch, bookmark), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsRecoverable(error)) { }
    }

    private async void RequestCloudHistory(string threadId, string? beforeMessageId, bool userInitiated)
    {
        if (_cloudSession is not { } s) return;
        var generation = _cloudGeneration;
        if (userInitiated) _readerActivityRequestAt = Environment.TickCount64;
        try
        {
            await _relay.RequestCloudHistoryAsync(new CloudReadHistoryRequest(s, threadId, beforeMessageId, userInitiated),
                _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsRecoverable(error))
        {
            // The next independent poll revalidates authorization and
            // reports the stored request status. Never retry as a Dot send.
        }
        finally
        {
            if (_cloudSession == s && _cloudGeneration == generation)
                _panels.ReleaseCloudHistoryRequest(threadId, beforeMessageId);
        }
    }
}
